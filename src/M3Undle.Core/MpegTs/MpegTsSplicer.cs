namespace M3Undle.Core.MpegTs;

/// <summary>
/// Follows the MPEG-TS stream one player receives, so that a different source can continue it. Players fix on the track
/// numbers (PIDs) and clock of the first source, and every provider has its own. After <see cref="BeginSplice"/> the new
/// source is rewritten to carry on with the first one's program tables, PIDs, clock and packet counters.
/// </summary>
internal sealed class MpegTsSplicer
{
    private const int PacketSize = 188;
    private const int NullPid = 0x1fff;
    private const long PcrTicksPer90k = 300;
    // The step from the last picture of the old source to the first of the new one: one frame at 25 fps.
    private const long SpliceGap90k = 3600;
    // Some sources never mark a picture as a clean start. After this much video, start anyway.
    private const long MaxWaitForCleanPicture90k = 3 * 90000;

    // What the player knows: the first source's tables and the position reached.
    private readonly PsiAssembler _outPat = new();
    private readonly PsiAssembler _outPmt = new();
    private ProgramMap? _outProgram;
    private int _outPmtPid = -1;
    private readonly Dictionary<int, byte> _counters = [];
    private readonly Dictionary<int, long> _lastTimes = [];
    private long? _lastPcr90k;
    // Pictures are sent in another order than they are shown, so this can be ahead of the last decode time.
    private long? _lastShown;

    // The source being rewritten. Unused until the first splice.
    private bool _splicing;
    private PsiAssembler _inPat = new();
    private PsiAssembler _inPmt = new();
    private int _inPmtPid = -1;
    private int _inPcrPid = -1;
    private Dictionary<int, int>? _pids;
    private readonly HashSet<int> _accepted = [];
    private long? _inPcr90k;
    private long? _firstVideoTime;
    private long _offset90k;
    private bool _started;

    /// <summary>True once enough of the first source has been seen for another one to continue it.</summary>
    public bool CanContinue => !Unusable && _outProgram?.Main is not null && _lastTimes.Count > 0;

    /// <summary>True when the new source's video or main audio uses another codec, which players can't follow.</summary>
    public bool Incompatible { get; private set; }

    /// <summary>True when what the player receives is being rewritten.</summary>
    public bool IsSpliced => _splicing;

    private bool Unusable { get; set; }

    /// <summary>The data that follows comes from another source.</summary>
    public void BeginSplice()
    {
        _splicing = true;
        _inPat = new PsiAssembler();
        _inPmt = new PsiAssembler();
        _inPmtPid = -1;
        _inPcrPid = -1;
        _pids = null;
        _accepted.Clear();
        _inPcr90k = null;
        _firstVideoTime = null;
        _started = false;
    }

    /// <summary>Returns what the player should receive. The first source passes through unchanged.</summary>
    public ReadOnlyMemory<byte> Process(ReadOnlyMemory<byte> data)
    {
        if (Unusable || Incompatible)
            return _splicing ? ReadOnlyMemory<byte>.Empty : data;

        if (!IsAligned(data.Span))
        {
            // Not packetized, so there is nothing to follow or continue.
            Unusable = true;
            Incompatible = _splicing;
            return _splicing ? ReadOnlyMemory<byte>.Empty : data;
        }

        if (!_splicing)
        {
            for (var offset = 0; offset < data.Length; offset += PacketSize)
                Follow(data.Span.Slice(offset, PacketSize));
            return data;
        }

        var output = new List<byte>(data.Length + (4 * PacketSize));
        for (var offset = 0; offset < data.Length && !Incompatible; offset += PacketSize)
            Rewrite(data.Span.Slice(offset, PacketSize), output);
        return output.ToArray();
    }

    private void Follow(ReadOnlySpan<byte> packet)
    {
        var pid = Pid(packet);
        if (pid == NullPid)
            return;

        if (HasPayload(packet))
            _counters[pid] = (byte)(packet[3] & 0x0f);

        if (pid == 0)
        {
            if (_outPat.Add(packet) && ParsePmtPid(_outPat.Section) is { } pmtPid)
                _outPmtPid = pmtPid;
            return;
        }

        if (pid == _outPmtPid)
        {
            if (_outPmt.Add(packet) && ProgramMap.Parse(_outPmt.Section) is { } program)
                _outProgram = program;
            return;
        }

        if (_outProgram is null)
            return;

        if (pid == _outProgram.PcrPid && ReadPcr90k(packet) is { } pcr)
            _lastPcr90k = pcr;
        if (ReadPesTime(packet) is { } time && _outProgram.Find(pid) is not null)
        {
            _lastTimes[pid] = time;
            FollowShown(ReadShownTime(packet));
        }
    }

    private void Rewrite(ReadOnlySpan<byte> packet, List<byte> output)
    {
        var pid = Pid(packet);
        if (pid == NullPid)
        {
            // Filler that keeps the player's connection alive.
            output.AddRange(packet);
            return;
        }

        if (pid == 0)
        {
            if (_inPat.Add(packet) && ParsePmtPid(_inPat.Section) is { } pmtPid)
                _inPmtPid = pmtPid;
            return;
        }

        if (pid == _inPmtPid)
        {
            if (_inPmt.Add(packet) && ProgramMap.Parse(_inPmt.Section) is { } program)
            {
                _inPcrPid = program.PcrPid;
                _pids = MapPids(program);
                Incompatible = _pids is null;
                if (_started && !Incompatible)
                    WriteTables(output);
            }

            return;
        }

        if (_pids is null)
            return;

        var pcr = pid == _inPcrPid ? ReadPcr90k(packet) : null;
        if (pcr is not null)
            _inPcr90k = pcr;

        var mapped = _pids.TryGetValue(pid, out var outPid);
        if (!_started)
        {
            if (!mapped || outPid != _outProgram!.Main!.Pid || !TryStart(packet))
                return;
            WriteTables(output);
        }

        if (pcr is not null && (!mapped || outPid != _outProgram!.PcrPid))
            WritePcrOnly(output, pcr.Value + _offset90k);
        if (mapped)
            WritePacket(packet, pid, outPid, output);
    }

    // Decides where the new source takes over, and how far its clock is moved.
    private bool TryStart(ReadOnlySpan<byte> packet)
    {
        if (ReadPesTime(packet) is not { } time)
            return false;

        _firstVideoTime ??= time;
        if (_outProgram!.Main!.IsVideo
            && !IsCleanPicture(packet, _outProgram.Main.Codec)
            && MpegTsTimestamp.Delta(_firstVideoTime.Value, time) < MaxWaitForCleanPicture90k)
            return false;

        // After everything the player already has, on every track.
        var last = _lastTimes.Values.Aggregate((a, b) => MpegTsTimestamp.Delta(a, b) > 0 ? b : a);
        _offset90k = last + SpliceGap90k - time;
        // Otherwise the first pictures would be shown before the last ones of the old source.
        if (_lastShown is { } lastShown && ReadShownTime(packet) is { } shown && MpegTsTimestamp.Delta(lastShown, shown + _offset90k) < SpliceGap90k)
            _offset90k = lastShown + SpliceGap90k - shown;
        if (_inPcr90k is { } pcr && _lastPcr90k is { } lastPcr && MpegTsTimestamp.Delta(lastPcr, pcr + _offset90k) <= 0)
            _offset90k = lastPcr + SpliceGap90k - pcr;

        _started = true;
        return true;
    }

    private void WritePacket(ReadOnlySpan<byte> packet, int pid, int outPid, List<byte> output)
    {
        var time = ReadPesTime(packet);
        if (IsUnitStart(packet))
        {
            var isLate = time is { } value
                && _lastTimes.TryGetValue(outPid, out var last)
                && !_accepted.Contains(pid)
                && MpegTsTimestamp.Delta(last, value + _offset90k) <= 0;
            // Without a readable time the packet would keep the old source's clock.
            if (isLate || (time is null && HasPesTime(packet)))
                _accepted.Remove(pid);
            else
                _accepted.Add(pid);
        }

        // Skip a track until its first whole unit after the splice.
        if (!_accepted.Contains(pid))
            return;

        Span<byte> copy = stackalloc byte[PacketSize];
        packet.CopyTo(copy);
        SetPid(copy, outPid);
        SetCounter(copy, outPid);
        if (HasPcr(copy))
        {
            var moved = ReadPcr90k(copy)!.Value + _offset90k;
            WritePcr(copy, moved);
            if (outPid == _outProgram!.PcrPid)
                _lastPcr90k = Wrap(moved);
        }

        if (time is { } original)
        {
            ShiftPesTimes(copy);
            _lastTimes[outPid] = Wrap(original + _offset90k);
            FollowShown(ReadShownTime(copy));
        }

        output.AddRange(copy);
    }

    private void FollowShown(long? time)
    {
        // A second or more back is a source that restarted its clock, not a reordered picture.
        if (time is { } shown && (_lastShown is not { } last || MpegTsTimestamp.Delta(last, shown) is > 0 or <= -90000))
            _lastShown = shown;
    }

    private void WriteTables(List<byte> output)
    {
        foreach (var (pid, packets) in new[] { (0, _outPat.Packets), (_outPmtPid, _outPmt.Packets) })
        {
            foreach (var original in packets)
            {
                var copy = (byte[])original.Clone();
                SetCounter(copy, pid);
                output.AddRange(copy);
            }
        }
    }

    private void WritePcrOnly(List<byte> output, long pcr90k)
    {
        Span<byte> packet = stackalloc byte[PacketSize];
        packet.Fill(0xff);
        packet[0] = 0x47;
        packet[1] = 0;
        SetPid(packet, _outProgram!.PcrPid);
        // Adaptation field only: such a packet repeats the counter instead of advancing it.
        packet[3] = (byte)(0x20 | _counters.GetValueOrDefault(_outProgram.PcrPid));
        packet[4] = PacketSize - 5;
        packet[5] = 0x10;
        packet[10] = 0x7e;
        packet[11] = 0;
        WritePcr(packet, pcr90k);
        _lastPcr90k = Wrap(pcr90k);
        output.AddRange(packet);
    }

    // The new source's PID for each track the player knows. Null when a main track has no match.
    private Dictionary<int, int>? MapPids(ProgramMap input)
    {
        var map = new Dictionary<int, int>();
        foreach (var track in _outProgram!.Tracks.Where(x => x.IsVideo || x.IsAudio))
        {
            var match = input.Tracks.FirstOrDefault(x => x.Codec == track.Codec && !map.ContainsKey(x.Pid));
            if (match is not null)
                map[match.Pid] = track.Pid;
            else if (track == _outProgram.Main || track == _outProgram.Tracks.First(x => x.IsAudio == track.IsAudio && x.IsVideo == track.IsVideo))
                return null;
        }

        return map;
    }

    private void SetCounter(Span<byte> packet, int pid)
    {
        var last = _counters.TryGetValue(pid, out var value) ? value : (byte)0x0f;
        var next = HasPayload(packet) ? (byte)((last + 1) & 0x0f) : last;
        _counters[pid] = next;
        packet[3] = (byte)((packet[3] & 0xf0) | next);
    }

    private static bool IsAligned(ReadOnlySpan<byte> data)
    {
        if (data.Length % PacketSize != 0)
            return false;
        for (var offset = 0; offset < data.Length; offset += PacketSize)
        {
            if (data[offset] != 0x47)
                return false;
        }

        return true;
    }

    private static int Pid(ReadOnlySpan<byte> packet) => ((packet[1] & 0x1f) << 8) | packet[2];

    private static void SetPid(Span<byte> packet, int pid)
    {
        packet[1] = (byte)((packet[1] & 0xe0) | (pid >> 8));
        packet[2] = (byte)pid;
    }

    private static bool IsUnitStart(ReadOnlySpan<byte> packet) => (packet[1] & 0x40) != 0;

    private static bool HasPayload(ReadOnlySpan<byte> packet) => (packet[3] & 0x10) != 0;

    private static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> packet)
    {
        if (!HasPayload(packet))
            return [];
        var offset = (packet[3] & 0x20) != 0 ? 5 + packet[4] : 4;
        return offset < PacketSize ? packet[offset..] : [];
    }

    private static bool HasPcr(ReadOnlySpan<byte> packet)
        => (packet[3] & 0x20) != 0 && packet[4] >= 7 && (packet[5] & 0x10) != 0;

    private static long? ReadPcr90k(ReadOnlySpan<byte> packet)
        => HasPcr(packet)
            ? ((long)packet[6] << 25) | ((long)packet[7] << 17) | ((long)packet[8] << 9) | ((long)packet[9] << 1) | ((long)packet[10] >> 7)
            : null;

    // Keeps the 27 MHz remainder, which only depends on the part that does not move.
    private static void WritePcr(Span<byte> packet, long pcr90k)
    {
        var value = Wrap(pcr90k);
        packet[6] = (byte)(value >> 25);
        packet[7] = (byte)(value >> 17);
        packet[8] = (byte)(value >> 9);
        packet[9] = (byte)(value >> 1);
        packet[10] = (byte)((byte)(value << 7) | (packet[10] & 0x7f));
    }

    private static bool IsPesStart(ReadOnlySpan<byte> payload)
        => payload.Length >= 9 && payload[0] == 0 && payload[1] == 0 && payload[2] == 1;

    private static bool HasPesTime(ReadOnlySpan<byte> packet)
    {
        var payload = Payload(packet);
        return IsPesStart(payload) && (payload[7] & 0x80) != 0;
    }

    // The decode time, or the presentation time when that is all there is.
    private static long? ReadPesTime(ReadOnlySpan<byte> packet)
    {
        if (!IsUnitStart(packet) || !HasPesTime(packet))
            return null;
        var payload = Payload(packet);
        var hasDecodeTime = (payload[7] & 0x40) != 0;
        var offset = hasDecodeTime ? 14 : 9;
        return payload.Length >= offset + 5 ? ReadTime(payload[offset..]) : null;
    }

    private static long? ReadShownTime(ReadOnlySpan<byte> packet)
    {
        var payload = Payload(packet);
        return HasPesTime(packet) && payload.Length >= 14 ? ReadTime(payload[9..]) : null;
    }

    private void ShiftPesTimes(Span<byte> packet)
    {
        var start = PacketSize - Payload(packet).Length;
        WriteTime(packet[(start + 9)..], ReadTime(packet[(start + 9)..]) + _offset90k);
        if ((packet[start + 7] & 0x40) != 0)
            WriteTime(packet[(start + 14)..], ReadTime(packet[(start + 14)..]) + _offset90k);
    }

    private static long ReadTime(ReadOnlySpan<byte> x)
        => ((long)((x[0] >> 1) & 0x07) << 30) | ((long)x[1] << 22) | ((long)(x[2] >> 1) << 15) | ((long)x[3] << 7) | ((long)x[4] >> 1);

    private static void WriteTime(Span<byte> x, long time)
    {
        time = Wrap(time);
        x[0] = (byte)((x[0] & 0xf1) | (int)((time >> 29) & 0x0e));
        x[1] = (byte)(time >> 22);
        x[2] = (byte)((int)((time >> 14) & 0xfe) | 1);
        x[3] = (byte)(time >> 7);
        x[4] = (byte)((int)((time << 1) & 0xfe) | 1);
    }

    private static long Wrap(long time) => ((time % MpegTsTimestamp.Wrap) + MpegTsTimestamp.Wrap) % MpegTsTimestamp.Wrap;

    // A picture a decoder can start from: marked by the source, or carrying the codec's parameter sets.
    private static bool IsCleanPicture(ReadOnlySpan<byte> packet, string codec)
    {
        if ((packet[3] & 0x20) != 0 && packet[4] > 0 && (packet[5] & 0x40) != 0)
            return true;

        var payload = Payload(packet);
        for (var i = 0; i + 3 < payload.Length; i++)
        {
            if (payload[i] != 0 || payload[i + 1] != 0 || payload[i + 2] != 1)
                continue;
            var unit = payload[i + 3];
            if (codec switch
                {
                    "h264" => (unit & 0x1f) == 7,
                    "hevc" => ((unit >> 1) & 0x3f) is 32 or 33,
                    "mpeg2" => unit == 0xb3,
                    _ => false,
                })
                return true;
        }

        return false;
    }

    private static int? ParsePmtPid(ReadOnlySpan<byte> section)
    {
        for (var offset = 8; section.Length > 12 && section[0] == 0 && offset + 8 <= section.Length; offset += 4)
        {
            if (section[offset] != 0 || section[offset + 1] != 0)
                return ((section[offset + 2] & 0x1f) << 8) | section[offset + 3];
        }

        return null;
    }

    private sealed record Track(int Pid, string Codec, bool IsVideo, bool IsAudio);

    private sealed record ProgramMap(int PcrPid, IReadOnlyList<Track> Tracks)
    {
        /// <summary>The track that sets the pace: the video, or the audio of a radio channel.</summary>
        public Track? Main { get; } = Tracks.FirstOrDefault(x => x.IsVideo) ?? Tracks.FirstOrDefault(x => x.IsAudio);

        public Track? Find(int pid) => Tracks.FirstOrDefault(x => x.Pid == pid);

        public static ProgramMap? Parse(ReadOnlySpan<byte> section)
        {
            if (section.Length < 16 || section[0] != 0x02)
                return null;

            var tracks = new List<Track>();
            var end = section.Length - 4;
            var offset = 12 + (((section[10] & 0x0f) << 8) | section[11]);
            while (offset + 5 <= end)
            {
                var infoLength = ((section[offset + 3] & 0x0f) << 8) | section[offset + 4];
                var info = section.Slice(offset + 5, Math.Clamp(end - offset - 5, 0, infoLength));
                var codec = Codec(section[offset], info);
                tracks.Add(new Track(
                    ((section[offset + 1] & 0x1f) << 8) | section[offset + 2],
                    codec,
                    IsVideo: codec is "h264" or "hevc" or "mpeg2",
                    IsAudio: codec is "mp2" or "aac" or "latm" or "ac3" or "eac3"));
                offset += 5 + infoLength;
            }

            return new ProgramMap(((section[8] & 0x1f) << 8) | section[9], tracks);
        }

        private static string Codec(byte type, ReadOnlySpan<byte> info) => type switch
        {
            0x01 or 0x02 => "mpeg2",
            0x1b => "h264",
            0x24 => "hevc",
            0x03 or 0x04 => "mp2",
            0x0f => "aac",
            0x11 => "latm",
            0x81 => "ac3",
            0x87 => "eac3",
            // European broadcasts name the codec in a descriptor.
            0x06 when HasDescriptor(info, 0x6a) => "ac3",
            0x06 when HasDescriptor(info, 0x7a) => "eac3",
            _ => $"other-{type:x2}",
        };

        private static bool HasDescriptor(ReadOnlySpan<byte> info, byte tag)
        {
            for (var i = 0; i + 2 <= info.Length; i += 2 + info[i + 1])
            {
                if (info[i] == tag)
                    return true;
            }

            return false;
        }
    }

    // Collects a program table, which can span packets, and keeps the packets it came in.
    private sealed class PsiAssembler
    {
        private readonly List<byte> _bytes = [];
        private readonly List<byte[]> _pending = [];
        private byte[] _section = [];

        public ReadOnlySpan<byte> Section => _section;

        public IReadOnlyList<byte[]> Packets { get; private set; } = [];

        /// <summary>True when this packet completed the table.</summary>
        public bool Add(ReadOnlySpan<byte> packet)
        {
            var payload = Payload(packet);
            if (IsUnitStart(packet))
            {
                _bytes.Clear();
                _pending.Clear();
                if (payload.IsEmpty || 1 + payload[0] >= payload.Length)
                    return false;
                payload = payload[(1 + payload[0])..];
            }
            else if (_pending.Count == 0)
            {
                return false;
            }

            _pending.Add(packet.ToArray());
            foreach (var value in payload)
                _bytes.Add(value);

            if (_bytes.Count < 3)
                return false;
            var length = 3 + (((_bytes[1] & 0x0f) << 8) | _bytes[2]);
            if (_bytes.Count < length)
                return false;

            _section = [.. _bytes.Take(length)];
            Packets = [.. _pending];
            _pending.Clear();
            return true;
        }
    }
}
