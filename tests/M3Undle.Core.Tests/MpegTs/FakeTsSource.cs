namespace M3Undle.Core.Tests.MpegTs;

/// <summary>A small MPEG-TS source: one picture and one piece of audio per packet, with the clock on the video track.</summary>
internal sealed class FakeTsSource(int pmt, int video, int audio, long clock)
{
    private readonly Dictionary<int, int> _counters = [];
    private long _time = clock;

    private const long Wrap = 1L << 33;

    public byte VideoType { get; init; } = 0x1b;

    public byte AudioType { get; init; } = 0x0f;

    /// <summary>Sends pictures in another order than they are shown, as with B-frames. Every fourth is an I-frame.</summary>
    public bool Reorders { get; init; }

    public byte[] Play(int frames, bool cleanPictures = true)
    {
        var output = new List<byte>();
        for (var i = 0; i < frames; i++)
        {
            output.AddRange(Table(0, [0x00, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, (byte)(0xe0 | (pmt >> 8)), (byte)pmt, 0, 0, 0, 0]));
            output.AddRange(Table(pmt,
            [
                0x02, 0xb0, 23, 0, 1, 0xc1, 0, 0, (byte)(0xe0 | (video >> 8)), (byte)video, 0xf0, 0,
                VideoType, (byte)(0xe0 | (video >> 8)), (byte)video, 0xf0, 0,
                AudioType, (byte)(0xe0 | (audio >> 8)), (byte)audio, 0xf0, 0, 0, 0, 0, 0,
            ]));
            output.AddRange(Media(video, 0xe0, _time, withClock: true, Reorders ? new[] { 1, 3, 0, 0 }[i % 4] * 3600 : null, cleanPictures ? [0, 0, 1, 0x67] : [0, 0, 1, 0x41]));
            output.AddRange(Media(audio, 0xc0, _time + 500, withClock: false, null, [0xff, 0xf1]));
            _time = (_time + 3600) % Wrap;
        }

        return [.. output];
    }

    private byte[] Table(int pid, byte[] section)
    {
        var packet = Header(pid);
        packet[3] |= 0x10;
        packet[4] = 0;
        section.CopyTo(packet, 5);
        return packet;
    }

    private byte[] Media(int pid, byte streamId, long time, bool withClock, long? shownLater, byte[] body)
    {
        var packet = Header(pid);
        packet[3] |= (byte)(withClock ? 0x30 : 0x10);
        var at = 4;
        if (withClock)
        {
            var pcr = (time - 1000 + Wrap) % Wrap;
            (packet[4], packet[5]) = (7, 0x10);
            (packet[6], packet[7], packet[8], packet[9]) = ((byte)(pcr >> 25), (byte)(pcr >> 17), (byte)(pcr >> 9), (byte)(pcr >> 1));
            (packet[10], packet[11]) = ((byte)((pcr << 7) | 0x7e), 0);
            at = 12;
        }

        byte[] times = shownLater is { } later
            ? [0xc0, 10, .. Time(0x31, (time + later) % Wrap), .. Time(0x11, time)]
            : [0x80, 5, .. Time(0x21, time)];
        byte[] pes = [0, 0, 1, streamId, 0, 0, 0x80, .. times, .. body];
        pes.CopyTo(packet, at);
        return packet;
    }

    private static byte[] Time(byte marker, long time) =>
        [(byte)(marker | (time >> 29 & 0x0e)), (byte)(time >> 22), (byte)(time >> 14 | 1), (byte)(time >> 7), (byte)(time << 1 | 1)];

    private byte[] Header(int pid)
    {
        var packet = new byte[188];
        Array.Fill(packet, (byte)0xff);
        var counter = _counters[pid] = (_counters.GetValueOrDefault(pid, 6) + 1) & 0x0f;
        (packet[0], packet[1], packet[2], packet[3]) = (0x47, (byte)(0x40 | (pid >> 8)), (byte)pid, (byte)counter);
        return packet;
    }
}
