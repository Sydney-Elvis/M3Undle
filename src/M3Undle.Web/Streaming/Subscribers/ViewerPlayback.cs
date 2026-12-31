using M3Undle.Core.MpegTs;

namespace M3Undle.Web.Streaming.Subscribers;

/// <summary>
/// What stays the same for one viewer of a channel with backups while the source behind it changes: the open response
/// and the position the player has reached.
/// </summary>
public sealed class ViewerPlayback
{
    internal MpegTsSplicer Splicer { get; } = new();

    internal string ClientId { get; } = Guid.NewGuid().ToString("N");

    internal DateTimeOffset ConnectedUtc { get; } = DateTimeOffset.UtcNow;

    internal long BytesSent { get; set; }
}
