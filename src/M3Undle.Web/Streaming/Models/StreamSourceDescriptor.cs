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
    TimeSpan? StartupBudget = null)
{
    public ChannelSessionKey SessionKey => new(ProviderId, ProviderChannelId);
}

