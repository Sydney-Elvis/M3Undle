using M3Undle.Web.Application;

namespace M3Undle.Web.Streaming.Models;

public sealed record StreamSourceDescriptor(
    string ProfileId,
    string ProviderId,
    string ProviderChannelId,
    string StreamUrl,
    string DisplayName,
    string RequestedRoute,
    string? UserAgent,
    string? RemoteIp,
    int? TunerLimit = null,
    bool ForceMpegTs = false,
    // Set only when another source can take over: one attempt, limited to this long, and
    // nothing counts as started until media has arrived. Null keeps the reconnect loop.
    TimeSpan? StartupBudget = null,
    // The published channel this source plays, set only when it has backups. Viewers of one
    // channel share whichever source is playing, while limits still count per provider.
    string? PublishedChannelKey = null,
    // The name of the login that asked for it, or null when none is required.
    string? Login = null,
    // The published entry, to read the channel's sources again when this one fails. Set only when it has backups.
    ChannelIndexEntry? Entry = null)
{
    public ChannelSessionKey SessionKey => new(ProviderId, ProviderChannelId);
}

