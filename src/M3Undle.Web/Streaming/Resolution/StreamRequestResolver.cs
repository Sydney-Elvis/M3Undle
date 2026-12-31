using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Security;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Streaming.Observability;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Streaming.Resolution;

public sealed class StreamRequestResolver(ApplicationDbContext db, ILogger<StreamRequestResolver> logger)
{
    public async Task<StreamResolveResult> ResolveAsync(string streamKey, HttpContext context, CancellationToken ct)
    {
        var access = context.GetResolvedClientAccess();

        var snapshot = await db.Snapshots
            .AsNoTracking()
            .Where(x => x.Status == "active" && x.ProfileId == access.Binding.ActiveProfileId)
            .OrderByDescending(x => x.CreatedUtc)
            .FirstOrDefaultAsync(ct);

        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.ChannelIndexPath))
        {
            return StreamResolveResult.Fail(
                StatusCodes.Status503ServiceUnavailable,
                "No active snapshot is available for this profile.");
        }

        var idxPath = ChannelIndexStore.GetIdxPath(snapshot.ChannelIndexPath);
        var entry = await ChannelIndexStore.TryLookupAsync(
            snapshot.SnapshotId,
            snapshot.ChannelIndexPath,
            idxPath,
            streamKey,
            ct);

        if (entry is null)
        {
            return StreamResolveResult.Fail(
                StatusCodes.Status404NotFound,
                $"Unknown stream key '{streamKey}'.");
        }

        var routeMode = ResolveRouteMode(context.Request.Path);
        if (routeMode == StreamRouteMode.DirectRelay)
        {
            return StreamResolveResult.SuccessDirect(entry);
        }

        var providerChannel = await ResolveProviderChannelAsync(entry, ct);
        var providerId = providerChannel?.ProviderId ?? entry.ProviderId;
        var providerChannelId = providerChannel?.ProviderChannelId;
        var streamUrl = providerChannel?.StreamUrl ?? entry.StreamUrl;

        if (string.IsNullOrWhiteSpace(providerId))
        {
            // Legacy snapshot fallback: no provider-channel identity available yet.
            logger.LogWarning(
                "Falling back to direct relay for stream key {StreamKey}: provider channel identity not found.",
                streamKey);
            return StreamResolveResult.SuccessDirect(entry);
        }

        providerChannelId = string.IsNullOrWhiteSpace(providerChannelId)
            ? $"snapshot:{entry.StreamKey}"
            : providerChannelId;

        // Source order is read on every tune, so a change applies without a rebuild.
        // The HLS routes wrap the same shared sessions, so they need the same sources.
        var (channelId, assigned) = routeMode == StreamRouteMode.SharedLiveSession || context.Request.Path.StartsWithSegments("/hls", StringComparison.OrdinalIgnoreCase)
            ? await ReadSharedGroupSourcesAsync(entry, ct)
                ?? await ReadAssignedSourcesAsync(access.Binding.ActiveProfileId, entry.ChannelId, providerChannelId, ct)
            : (null, []);
        var hasBackups = assigned.Count > 1;
        // Assigned sources also cover a channel whose own provider channel has been deleted.
        var sources = assigned.Count > 0 ? assigned : [new ProviderChannelLookup(providerId, providerChannelId, streamUrl)];

        var descriptors = await DescribeSourcesAsync(
            new StreamSourceDescriptor(
                ProfileId: access.Binding.ActiveProfileId,
                ProviderId: providerId,
                ProviderChannelId: providerChannelId,
                StreamUrl: streamUrl,
                DisplayName: entry.DisplayName,
                RequestedRoute: context.Request.Path.Value ?? "/stream",
                UserAgent: context.Request.Headers.UserAgent.ToString(),
                RemoteIp: RemoteIpAddressFormatter.Format(context.Connection.RemoteIpAddress),
                PublishedChannelKey: hasBackups ? $"{access.Binding.ActiveProfileId}:{channelId}" : null,
                Login: context.GetLogin()?.Name,
                Entry: hasBackups ? entry : null),
            sources,
            ct);

        if (descriptors.Count == 0)
        {
            // A known-but-disabled provider must not degrade to an unmonitored, uncapped
            // direct relay: reject so admission and monitoring guarantees stay intact.
            logger.LogWarning(
                "Rejecting stream key {StreamKey}: provider {ProviderId} is not enabled for the active profile.",
                streamKey,
                providerId);
            return StreamResolveResult.Fail(
                StatusCodes.Status503ServiceUnavailable,
                "The provider for this stream is not enabled for the active profile.");
        }

        var descriptor = descriptors[0];

        return routeMode switch
        {
            StreamRouteMode.SharedLiveSession => StreamResolveResult.SuccessShared(entry, descriptor)
                with { Candidates = hasBackups ? descriptors : null },
            StreamRouteMode.DirectRelayWithDescriptor => StreamResolveResult.SuccessDirect(entry, descriptor)
                with { Candidates = hasBackups ? descriptors : null },
            _ => StreamResolveResult.SuccessDirect(entry),
        };
    }

    /// <summary>Reads the sources of a channel with backups again, for someone who is already watching it.</summary>
    internal async Task<IReadOnlyList<StreamSourceDescriptor>> ReadSourcesAsync(StreamSourceDescriptor watched, CancellationToken ct)
    {
        var entry = watched.Entry ?? throw new ArgumentException("The channel has no backups.", nameof(watched));
        var providerChannelId = (await ResolveProviderChannelAsync(entry, ct))?.ProviderChannelId ?? entry.ProviderChannelId ?? string.Empty;
        var (_, sources) = await ReadSharedGroupSourcesAsync(entry, ct)
            ?? await ReadAssignedSourcesAsync(watched.ProfileId, entry.ChannelId, providerChannelId, ct);
        return await DescribeSourcesAsync(watched, sources, ct);
    }

    // One descriptor for each source whose provider is enabled for the profile.
    private async Task<List<StreamSourceDescriptor>> DescribeSourcesAsync(
        StreamSourceDescriptor channel, List<ProviderChannelLookup> sources, CancellationToken ct)
    {
        var descriptors = new List<StreamSourceDescriptor>(sources.Count);
        foreach (var source in sources)
        {
            var provider = await db.ProfileProviders
                .AsNoTracking()
                .Where(x => x.ProfileId == channel.ProfileId
                            && x.ProviderId == source.ProviderId
                            && x.Enabled
                            && x.Provider.Enabled)
                .Select(x => new { x.Provider.MaxConcurrentStreams, x.Provider.ForceMpegTs })
                .FirstOrDefaultAsync(ct);
            if (provider is null)
                continue;

            descriptors.Add(channel with
            {
                ProviderId = source.ProviderId,
                ProviderChannelId = source.ProviderChannelId,
                StreamUrl = source.StreamUrl,
                TunerLimit = provider.MaxConcurrentStreams is > 0 ? provider.MaxConcurrentStreams : null,
                ForceMpegTs = provider.ForceMpegTs,
            });
        }

        return descriptors;
    }

    // A shared group's channel has the group's backups, in every profile. Null when it is not from a shared group.
    private async Task<(string? ChannelId, List<ProviderChannelLookup> Sources)?> ReadSharedGroupSourcesAsync(
        ChannelIndexEntry entry,
        CancellationToken ct)
    {
        // The stored channel is newer than the snapshot when a group was just made shared or a provider deleted.
        var stored = entry.ChannelId is null
            ? null
            : await db.CanonicalChannels
                .AsNoTracking()
                .Where(x => x.ChannelId == entry.ChannelId)
                .Select(x => new { x.PlacementKey, x.OriginProviderChannelId })
                .FirstOrDefaultAsync(ct);
        var providerChannelId = stored?.OriginProviderChannelId ?? entry.ProviderChannelId;

        if (PublishedChannelIdentity.CustomGroupIdOf(stored?.PlacementKey ?? entry.PlacementKey) is not { } groupId
            || !await db.SharedGroups.AnyAsync(x => x.SharedGroupId == groupId, ct))
            return null;

        var sources = await db.SharedGroupChannelSources
            .AsNoTracking()
            .Where(x => x.Channel.SharedGroupId == groupId && x.Channel.ProviderChannelId == providerChannelId && x.ProviderChannel.Active)
            .OrderBy(x => x.Priority)
            .Select(x => new ProviderChannelLookup(x.ProviderChannel.ProviderId, x.ProviderChannelId, x.ProviderChannel.StreamUrl))
            .ToListAsync(ct);

        return (entry.ChannelId ?? $"{groupId}:{providerChannelId}", sources);
    }

    private async Task<(string? ChannelId, List<ProviderChannelLookup> Sources)> ReadAssignedSourcesAsync(
        string profileId,
        string? publishedChannelId,
        string providerChannelId,
        CancellationToken ct)
    {
        var channelId = await db.ChannelSources
            .AsNoTracking()
            .Where(x => (x.ChannelId == publishedChannelId || x.ProviderChannelId == providerChannelId)
                        && x.Channel.ProfileId == profileId && x.Channel.Enabled)
            // The published channel's own list wins over another channel that uses this one as a source.
            .OrderByDescending(x => x.ChannelId == publishedChannelId)
            .ThenBy(x => x.Priority)
            .Select(x => x.ChannelId)
            .FirstOrDefaultAsync(ct);

        if (channelId is null)
            return (null, []);

        var sources = await db.ChannelSources
            .AsNoTracking()
            .Where(x => x.ChannelId == channelId && x.Enabled && x.ProviderChannel.Active)
            .OrderBy(x => x.Priority)
            .Select(x => new ProviderChannelLookup(x.ProviderId, x.ProviderChannelId, x.ProviderChannel.StreamUrl))
            .ToListAsync(ct);

        return (channelId, sources);
    }

    private async Task<ProviderChannelLookup?> ResolveProviderChannelAsync(ChannelIndexEntry entry, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(entry.ProviderChannelId))
        {
            var byId = await db.ProviderChannels
                .AsNoTracking()
                .Where(x => x.ProviderChannelId == entry.ProviderChannelId && x.Active)
                .Select(x => new ProviderChannelLookup(x.ProviderId, x.ProviderChannelId, x.StreamUrl))
                .FirstOrDefaultAsync(ct);

            if (byId is not null)
                return byId;
        }

        if (string.IsNullOrWhiteSpace(entry.StreamUrl))
            return null;

        return await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.StreamUrl == entry.StreamUrl && x.Active)
            .OrderByDescending(x => x.LastSeenUtc)
            .Select(x => new ProviderChannelLookup(x.ProviderId, x.ProviderChannelId, x.StreamUrl))
            .FirstOrDefaultAsync(ct);
    }

    private static StreamRouteMode ResolveRouteMode(PathString path)
    {
        if (path.StartsWithSegments("/movie", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/vod", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/series", StringComparison.OrdinalIgnoreCase))
        {
            return StreamRouteMode.DirectRelayWithDescriptor;
        }

        if (path.StartsWithSegments("/live", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/stream", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/tune", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/hdhr/tune", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/hdhr/auto", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/auto", StringComparison.OrdinalIgnoreCase)
            || IsNativeHdhrTunerPath(path))
        {
            return StreamRouteMode.SharedLiveSession;
        }

        if (path.StartsWithSegments("/hls", StringComparison.OrdinalIgnoreCase))
        {
            return StreamRouteMode.DirectRelayWithDescriptor;
        }

        return StreamRouteMode.DirectRelay;
    }

    private static bool IsNativeHdhrTunerPath(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (value.StartsWith("/hdhr/tuner", StringComparison.OrdinalIgnoreCase)
            && value.Length > "/hdhr/tuner".Length
            && char.IsDigit(value["/hdhr/tuner".Length]))
        {
            return true;
        }

        return value.StartsWith("/tuner", StringComparison.OrdinalIgnoreCase)
               && value.Length > "/tuner".Length
               && char.IsDigit(value["/tuner".Length]);
    }

    private sealed record ProviderChannelLookup(string ProviderId, string ProviderChannelId, string StreamUrl);
}

public enum StreamRouteMode
{
    DirectRelay = 0,
    SharedLiveSession = 1,
    DirectRelayWithDescriptor = 2,
}

public sealed record StreamResolveResult(
    bool IsSuccess,
    bool UseSharedSession,
    int? FailureStatusCode,
    string? FailureMessage,
    ChannelIndexEntry? Entry,
    StreamSourceDescriptor? SourceDescriptor)
{
    // Set when the channel has backup sources; SourceDescriptor is then the first of them.
    public IReadOnlyList<StreamSourceDescriptor>? Candidates { get; init; }

    public static StreamResolveResult Fail(int statusCode, string message)
        => new(false, false, statusCode, message, null, null);

    public static StreamResolveResult SuccessDirect(ChannelIndexEntry entry, StreamSourceDescriptor? descriptor = null)
        => new(true, false, null, null, entry, descriptor);

    public static StreamResolveResult SuccessShared(ChannelIndexEntry entry, StreamSourceDescriptor descriptor)
        => new(true, true, null, null, entry, descriptor);
}
