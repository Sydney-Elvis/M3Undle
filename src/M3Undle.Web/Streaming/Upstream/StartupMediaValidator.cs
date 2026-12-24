using System.Text;
using M3Undle.Web.Streaming.Models;

namespace M3Undle.Web.Streaming.Upstream;

// Decides whether a source that answered is actually sending media.
public static class StartupMediaValidator
{
    private const int PacketSize = 188;
    private const int RequiredPackets = 5;
    // Enough to find the packet boundary wherever the stream starts.
    private const int SniffBytes = PacketSize * (RequiredPackets + 1);
    private const int MaxInspectedBytes = 1024 * 1024;

    // Returns a stream that replays the inspected bytes, then continues with the source.
    public static async Task<Stream> ValidateAsync(Stream source, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var length = 0;

        while (true)
        {
            if (length == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);

            var read = await source.ReadAsync(buffer.AsMemory(length), ct);
            length += read;
            var data = buffer.AsSpan(0, length);
            var ended = read == 0;

            if (LooksLikeText(data))
                throw NoMedia("Source returned a web page, an error message or a playlist instead of media.");

            var offset = FindPacketBoundary(data);
            if (offset >= 0)
            {
                if (HasPayloadPacket(data[offset..]))
                    return new PrefixedStream(buffer.AsMemory(0, length), source);
            }
            else if (length >= SniffBytes || (ended && length > 0))
            {
                // Not MPEG-TS: any body that is not text counts.
                return new PrefixedStream(buffer.AsMemory(0, length), source);
            }

            if (ended || length >= MaxInspectedBytes)
                throw NoMedia("Source sent no media.");
        }
    }

    private static UpstreamConnectException NoMedia(string message)
        => new(message, UpstreamFailureKind.EndOfStream);

    private static bool LooksLikeText(ReadOnlySpan<byte> data)
    {
        var text = data.StartsWith(Encoding.UTF8.Preamble) ? data[Encoding.UTF8.Preamble.Length..] : data;
        while (text.Length > 0 && text[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            text = text[1..];

        return text.Length > 0
            && (text[0] is (byte)'<' or (byte)'{' or (byte)'[' || text.StartsWith("#EXT"u8));
    }

    private static int FindPacketBoundary(ReadOnlySpan<byte> data)
    {
        for (var offset = 0; offset < PacketSize && offset + (RequiredPackets * PacketSize) <= data.Length; offset++)
        {
            var aligned = true;
            for (var packet = 0; packet < RequiredPackets && aligned; packet++)
                aligned = data[offset + (packet * PacketSize)] == 0x47;

            if (aligned)
                return offset;
        }

        return -1;
    }

    // Null packets (PID 0x1FFF) only pad the stream.
    private static bool HasPayloadPacket(ReadOnlySpan<byte> data)
    {
        for (var start = 0; start + PacketSize <= data.Length; start += PacketSize)
        {
            if (data[start] == 0x47 && (((data[start + 1] & 0x1F) << 8) | data[start + 2]) != 0x1FFF)
                return true;
        }

        return false;
    }
}
