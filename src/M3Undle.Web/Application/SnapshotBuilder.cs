using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using M3Undle.Core.Epg;
using M3Undle.Core.Events;
using M3Undle.Core.M3u;
using M3Undle.Core.Providers;
using M3Undle.Web.Application.Epg;
using M3Undle.Web.Application.Notifications;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Observability;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace M3Undle.Web.Application;

/// <summary>
/// Scoped service that executes one full snapshot refresh cycle.
/// Created per run by <see cref="SnapshotRefreshService"/> via IServiceScopeFactory.
/// </summary>
public sealed class SnapshotBuilder(
    ApplicationDbContext db,
    ProviderFetcher fetcher,
    EpgSourceFetcher epgSourceFetcher,
    EpgSourceOutcomeRecorder epgOutcomeRecorder,
    NotificationOccurrenceWriter notificationWriter,
    EpgChannelMapper epgChannelMapper,
    EpgCompiler epgCompiler,
    XmltvParser xmltvParser,
    RuntimePaths runtimePaths,
    IWebHostEnvironment env,
    IOptions<SnapshotOptions> snapshotOptions,
    CustomGroupPageService customGroupService,
    IRefreshScheduleService refreshScheduleService,
    IEventService eventService,
    TimeProvider timeProvider,
    ILogger<SnapshotBuilder> logger,
    M3UndleMetrics? metrics = null)
{
    internal sealed record InterestRuleConfig(
        string MatchType,
        string MatchValue,
        string Action);

    internal sealed record GroupFilterConfig(
        string ProfileGroupFilterId,
        string OutputName,
        int? AutoNumStart,
        int? AutoNumEnd,
        int? SortOverride,
        string GroupMode,
        string TrackingPolicy,
        string? TrackingKeywords,
        IReadOnlyList<InterestRuleConfig>? InterestRules = null)
    {
        /// <summary>Place among the profile's groups; it does not affect numbering.</summary>
        public int? Position { get; init; }

        public GroupFilterConfig(
            string ProfileGroupFilterId,
            string OutputName,
            int? AutoNumStart,
            int? AutoNumEnd,
            int? SortOverride)
            : this(
                ProfileGroupFilterId,
                OutputName,
                AutoNumStart,
                AutoNumEnd,
                SortOverride,
                LineupReviewSemantics.GroupModeManualReview,
                LineupReviewSemantics.TrackingPolicyReview,
                null)
        {
        }

        public GroupFilterConfig(
            string ProfileGroupFilterId,
            string OutputName,
            int? AutoNumStart,
            int? AutoNumEnd,
            int? SortOverride,
            string GroupMode)
            : this(
                ProfileGroupFilterId,
                OutputName,
                AutoNumStart,
                AutoNumEnd,
                SortOverride,
                GroupMode,
                LineupReviewSemantics.TrackingPolicyReview,
                null)
        {
        }
    }
    internal sealed record ChannelBuildData(
        string ProviderChannelId,
        string? ProviderChannelKey,
        string DisplayName,
        string? StreamUrl,
        string ContentType,
        string? GroupTitle,
        string? TvgId,
        string? TvgName,
        string? LogoUrl,
        bool IsEvent = false,
        bool IsPlaceholder = false,
        string? EventContentKey = null,
        string? EventTitle = null,
        string? EventSport = null,
        string? EventLeague = null,
        string? EventParticipantsJson = null,
        string? ProviderId = null);
    internal sealed record ChannelOverride(
        string State,
        string? DisplayNameOverride,
        string? OutputGroupName,
        int? ChannelNumber,
        string? TvgIdOverride)
    {
        public ChannelOverride(string? OutputGroupName, int? ChannelNumber, string? TvgIdOverride)
            : this(LineupReviewSemantics.ChannelStateIncluded, null, OutputGroupName, ChannelNumber, TvgIdOverride)
        {
        }
    }

    // Keeps custom group output names from colliding with provider group raw names.
    internal const string CustomGroupKeyPrefix = "\u0002cg\u001f";

    private sealed record LineupMetricDeltas(int Added, int Removed, int Renamed, int MappingChanges);

    /// <summary>A provider's XMLTV sources and their parsed contents, ready to compile for any profile.</summary>
    private sealed record EpgData(
        IReadOnlyList<EpgSource> Sources,
        IReadOnlyDictionary<string, EpgCatalogue> Catalogues,
        bool? RecordRefreshMetrics);

    /// <summary>What a successful refresh of one provider hands to the profile builds.</summary>
    private sealed record ProviderSync(
        IReadOnlyList<ParsedProviderChannel> Channels,
        EpgData Epg,
        IReadOnlyList<string> ProfileIds);

    private sealed record ProviderRefreshLink(
        string ProviderId,
        int Priority,
        bool IsActiveProfile);

    /// <summary>Full refresh: fetch all enabled providers, sync to DB, then build snapshots.</summary>
    public Task<(bool Succeeded, string? ErrorSummary, IReadOnlySet<string> FetchedProviderIds, string? ChangeClass, IReadOnlySet<string> AffectedProfileIds)> RunAsync(CancellationToken cancellationToken)
        => RunAsync(RefreshRequest.Full, cancellationToken);

    /// <summary>Fetches the providers the request needs, syncs them to the DB, then builds its profiles.</summary>
    public async Task<(bool Succeeded, string? ErrorSummary, IReadOnlySet<string> FetchedProviderIds, string? ChangeClass, IReadOnlySet<string> AffectedProfileIds)> RunAsync(
        RefreshRequest request, CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["EventType"] = "Refresh" });

        var providers = await GetOrderedEnabledProvidersAsync(cancellationToken);

        if (providers.Count == 0)
        {
            logger.LogInformation("Snapshot refresh skipped — no enabled providers found.");
            return (false, null, new HashSet<string>(), null, new HashSet<string>());
        }

        bool anySucceeded = false;
        string? lastErrorSummary = null;
        string? aggregateChangeClass = ChangeClasses.None;
        var fetchedProviderIds = new HashSet<string>();
        var aggregateProfileIds = new HashSet<string>();
        var synced = new Dictionary<string, ProviderSync>(StringComparer.Ordinal);

        // Decided now rather than when the request was made: a run in between may have stored the data.
        var toFetch = request.FetchAll
            ? providers
            : await SelectProvidersToFetchAsync(providers, request, cancellationToken);

        var scheduleSettings = await refreshScheduleService.GetActiveProfileSettingsAsync(cancellationToken);
        var defaultIntervalHours = scheduleSettings?.Settings.IntervalHours;

        foreach (var provider in toFetch)
        {
            var (sync, error) = await SyncProviderAsync(provider, defaultIntervalHours, cancellationToken);
            if (error is not null) lastErrorSummary = error;
            if (sync is null) continue;

            synced[provider.ProviderId] = sync;
            if (sync.Channels.Count > 0) fetchedProviderIds.Add(provider.ProviderId);
            aggregateProfileIds.UnionWith(sync.ProfileIds);
        }

        if (request.BuildAll || !request.ProfileIds.IsEmpty)
            aggregateProfileIds.UnionWith(await GetBuildableProfileIdsAsync(request.BuildAll ? null : request.ProfileIds, cancellationToken));

        // A profile is built once, after all of its providers have synced. A provider that failed
        // contributes what it last synced.
        foreach (var profileId in aggregateProfileIds)
        {
            await SetUpFromStoredGroupsAsync(profileId, synced, cancellationToken);
            var (s, e, cc) = await BuildProfileAsync(profileId, synced, cancellationToken);
            if (s) anySucceeded = true;
            if (e is not null) lastErrorSummary = e;
            aggregateChangeClass = SnapshotChangeClassifier.Aggregate(aggregateChangeClass, cc);
        }

        foreach (var provider in providers.Where(x => synced.ContainsKey(x.ProviderId)))
            await PublishProviderBackOnlineIfNeededAsync(provider, cancellationToken);

        return (anySucceeded, lastErrorSummary, fetchedProviderIds, aggregateChangeClass, aggregateProfileIds);
    }

    /// <summary>
    /// Builds snapshots for all enabled providers without re-fetching. VOD/series channels are
    /// rebuilt from persisted catalog data (see LoadCachedCatalogChannelsAsync) rather than an
    /// in-memory fetch result — so, unlike before, this no longer depends on a full refresh
    /// having run earlier in the same process lifetime.
    /// </summary>
    public async Task<(bool Succeeded, string? ErrorSummary, string? ChangeClass, IReadOnlySet<string> AffectedProfileIds)> BuildOnlyAsync(
        CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["EventType"] = "Refresh" });

        var providers = await GetOrderedEnabledProvidersAsync(cancellationToken);

        if (providers.Count == 0)
        {
            logger.LogInformation("Snapshot build skipped — no enabled providers found.");
            return (false, null, null, new HashSet<string>());
        }

        bool anySucceeded = false;
        string? lastErrorSummary = null;
        string? aggregateChangeClass = ChangeClasses.None;

        var profileIds = await GetBuildableProfileIdsAsync(null, cancellationToken);
        var nothingSynced = new Dictionary<string, ProviderSync>(StringComparer.Ordinal);

        foreach (var profileId in profileIds)
        {
            await SetUpFromStoredGroupsAsync(profileId, nothingSynced, cancellationToken);
            var (s, e, cc) = await BuildProfileAsync(profileId, nothingSynced, cancellationToken);
            if (s) anySucceeded = true;
            if (e is not null) lastErrorSummary = e;
            aggregateChangeClass = SnapshotChangeClassifier.Aggregate(aggregateChangeClass, cc);
        }

        return (anySucceeded, lastErrorSummary, aggregateChangeClass, profileIds.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>Enabled profiles with an enabled provider, limited to <paramref name="profileIds"/> when given.</summary>
    private Task<List<string>> GetBuildableProfileIdsAsync(IReadOnlySet<string>? profileIds, CancellationToken cancellationToken)
    {
        var links = db.ProfileProviders
            .AsNoTracking()
            .Where(x => x.Enabled && x.Provider.Enabled && x.Profile.Enabled);
        if (profileIds is not null)
            links = links.Where(x => profileIds.Contains(x.ProfileId));

        return links.Select(x => x.ProfileId).Distinct().ToListAsync(cancellationToken);
    }

    private async Task<List<Provider>> SelectProvidersToFetchAsync(
        List<Provider> providers, RefreshRequest request, CancellationToken cancellationToken)
    {
        var wanted = request.FetchProviderIds.ToHashSet(StringComparer.Ordinal);
        foreach (var profileId in await GetBuildableProfileIdsAsync(request.ProfileIds, cancellationToken))
        {
            var linked = db.ProfileProviders.Where(x => x.ProfileId == profileId && x.Enabled).Select(x => x.ProviderId);
            wanted.UnionWith(await ProfileProviderLinks.WhereDownloadNeeded(db, profileId)
                .Where(x => linked.Contains(x.ProviderId))
                .Select(x => x.ProviderId)
                .ToListAsync(cancellationToken));
        }

        return providers.Where(x => wanted.Contains(x.ProviderId)).ToList();
    }

    /// <summary>
    /// Creates the group choices a profile does not have yet for providers that were not fetched in this
    /// run, as the fetch would have: a provider linked from stored data has none.
    /// </summary>
    private async Task SetUpFromStoredGroupsAsync(
        string profileId, IReadOnlyDictionary<string, ProviderSync> synced, CancellationToken cancellationToken)
    {
        var providerIds = await db.ProfileProviders
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Enabled && x.Provider.Enabled)
            .Select(x => x.ProviderId)
            .ToListAsync(cancellationToken);

        foreach (var providerId in providerIds.Where(x => !synced.ContainsKey(x)))
        {
            var isInitial = (await GetInitialProfileProviderSyncProfileIdsAsync(providerId, [profileId], cancellationToken)).Count > 0;
            if (await SyncGroupFiltersAsync(profileId, providerId, !isInitial, cancellationToken) == 0)
                continue;

            var now = DateTime.UtcNow;
            await SyncPendingChannelReviewsAsync(profileId, providerId, now, !isInitial, cancellationToken);
            await customGroupService.SyncPendingChannelReviewsAsync(profileId, providerId, now, cancellationToken);
        }
    }

    private async Task<List<Provider>> GetOrderedEnabledProvidersAsync(CancellationToken cancellationToken)
    {
        var providers = await db.Providers
            .AsNoTracking()
            .Where(x => x.Enabled)
            .ToListAsync(cancellationToken);

        if (providers.Count <= 1)
            return providers;

        var links = await db.ProfileProviders
            .AsNoTracking()
            .Where(x => x.Enabled && x.Provider.Enabled && x.Profile.Enabled)
            .Select(x => new ProviderRefreshLink(x.ProviderId, x.Priority, x.Profile.IsActive))
            .ToListAsync(cancellationToken);

        var linkLookup = links.ToLookup(x => x.ProviderId, StringComparer.Ordinal);

        return providers
            .OrderBy(provider => GetProviderRefreshRank(linkLookup[provider.ProviderId]))
            .ThenBy(provider => GetProviderRefreshPriority(linkLookup[provider.ProviderId]))
            .ThenBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(provider => provider.ProviderId, StringComparer.Ordinal)
            .ToList();
    }

    private static int GetProviderRefreshRank(IEnumerable<ProviderRefreshLink> links)
    {
        var materialized = links as IReadOnlyCollection<ProviderRefreshLink> ?? links.ToArray();
        if (materialized.Any(x => x.IsActiveProfile))
            return 0;
        if (materialized.Count > 0)
            return 1;
        return 2;
    }

    private static int GetProviderRefreshPriority(IEnumerable<ProviderRefreshLink> links)
    {
        var priorities = links.Select(x => x.Priority);
        return priorities.Any() ? priorities.Min() : int.MaxValue;
    }

    private async Task<(ProviderSync? Sync, string? ErrorSummary)> SyncProviderAsync(
        Provider provider, int? globalIntervalHours, CancellationToken cancellationToken)
    {
        // 1. Find all enabled profiles linked to this provider, ordered by priority
        var allProfileLinks = await db.ProfileProviders
            .AsNoTracking()
            .Where(x => x.ProviderId == provider.ProviderId && x.Enabled)
            .OrderBy(x => x.Priority)
            .ToListAsync(cancellationToken);

        if (allProfileLinks.Count == 0)
        {
            logger.LogInformation("Snapshot refresh skipped — provider {ProviderId} is not linked to any enabled profile.", provider.ProviderId);
            return (null, null);
        }

        var enabledProfileIds = await db.Profiles
            .AsNoTracking()
            .Where(x => allProfileLinks.Select(l => l.ProfileId).Contains(x.ProfileId) && x.Enabled)
            .Select(x => x.ProfileId)
            .ToHashSetAsync(cancellationToken);

        var activeLinks = allProfileLinks.Where(l => enabledProfileIds.Contains(l.ProfileId)).ToList();
        if (activeLinks.Count == 0)
        {
            logger.LogInformation("Snapshot refresh skipped — no enabled profiles linked to provider {ProviderId}.", provider.ProviderId);
            return (null, null);
        }

        var initialProfileProviderSyncProfileIds = await GetInitialProfileProviderSyncProfileIdsAsync(
            provider.ProviderId,
            activeLinks.Select(l => l.ProfileId).ToList(),
            cancellationToken);

        var profileId = activeLinks[0].ProfileId;

        // 2. Create FetchRun pre-saved as "running" (crash leaves it as "running", not "fail")
        var now = DateTime.UtcNow;
        var fetchRun = new FetchRun
        {
            FetchRunId = Guid.NewGuid().ToString(),
            ProviderId = provider.ProviderId,
            StartedUtc = now,
            Status = "running",
            Type = "snapshot",
        };
        db.FetchRuns.Add(fetchRun);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Starting snapshot refresh for provider {ProviderId}, {ProfileCount} profile(s).", provider.ProviderId, activeLinks.Count);

        // 3. Fetch playlist — failure is fatal (preserve last-known-good)
        PlaylistFetchResult playlistResult;
        var sw = Stopwatch.StartNew();
        try
        {
            playlistResult = await fetcher.FetchPlaylistAsync(provider, cancellationToken);
        }
        // Deliberately catches every exception type, not just the anticipated
        // ProviderFetchException/ProviderParseException/HttpRequestException/OperationCanceledException
        // set: an unanticipated exception (e.g. malformed provider JSON hitting an unguarded
        // TryGetProperty deep in the Xtream lineup path) previously escaped a narrower filter here
        // and aborted the entire refresh for every provider, not just the one with bad data —
        // confirmed live. This handler's whole purpose is "one provider's fetch/parse blowing up
        // must never take other providers down with it," so it can't afford to be selective.
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Playlist fetch/parse failed for provider \"{ProviderName}\" after {Elapsed}ms.", provider.Name, sw.ElapsedMilliseconds);
            metrics?.RecordProviderRefresh(provider.ProviderId, success: false, sw.Elapsed);
            notificationWriter.StageObservation(
                NotificationEvidenceKeys.ProviderFetch, NotificationSubjectKinds.Provider, provider.ProviderId,
                NotificationObservationOutcomes.Failed, DateTime.UtcNow, ClassifyProviderFailure(ex));
            await FailFetchRunAsync(fetchRun, ex.Message);
            await PublishSystemEventBestEffortAsync(
                SystemEventSeverity.Error,
                SystemEventTypes.ProviderFetchFailed,
                $"Provider '{provider.Name}' fetch failed",
                ex.Message,
                providerId: provider.ProviderId);
            return (null, ex.Message);
        }

        logger.LogInformation("Playlist fetched in {Elapsed}ms — {ChannelCount} channels for provider {ProviderId}.",
            sw.ElapsedMilliseconds, playlistResult.Channels.Count, provider.ProviderId);
        metrics?.RecordProviderRefresh(provider.ProviderId, success: true, sw.Elapsed);
        sw.Restart();

        // 3b. A fetch that "succeeds" but looks wrong (empty, or a fraction of the lineup we already
        // have) is treated like a failed one: write nothing and keep the last known-good lineup.
        var heldSummary = await HoldSuspectFetchAsync(provider, profileId, fetchRun, playlistResult, cancellationToken);
        if (heldSummary is not null)
            return (null, heldSummary);

        // 4. Probe Xtream API for capability/expiry (non-fatal, updates fields in place)
        if (provider.XtreamBaseUrl is null)
            await UpdateXtreamCapabilityAsync(provider, cancellationToken);
        else
            await UpdateXtreamExpiryAsync(provider, playlistResult.AccountInfo, cancellationToken);

        // 5. EPG fetch + DB sync
        EpgData epg;
        var stage = "xmltv";
        try
        {
            epg = await FetchEpgAsync(provider, sw, globalIntervalHours, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            sw.Restart();

            stage = "groups";
            var groupNameToId = await SyncProviderGroupsAsync(provider.ProviderId, playlistResult.Channels, playlistResult.CatalogItems, now, cancellationToken);
            logger.LogInformation("Groups synced in {Elapsed}ms for provider {ProviderId}.", sw.ElapsedMilliseconds, provider.ProviderId);
            sw.Restart();

            stage = "catalog-items";
            await SyncCatalogItemsAsync(provider, playlistResult.Channels, playlistResult.CatalogItems, groupNameToId, now, cancellationToken);
            logger.LogInformation("Catalog browse index synced in {Elapsed}ms for provider {ProviderId}.", sw.ElapsedMilliseconds, provider.ProviderId);
            sw.Restart();

            stage = "group-filters";
            foreach (var link in activeLinks)
            {
                var isInitialProfileProviderSync = initialProfileProviderSyncProfileIds.Contains(link.ProfileId);
                await SyncGroupFiltersAsync(link.ProfileId, provider.ProviderId, !isInitialProfileProviderSync, cancellationToken);
                // Catalog exclusion decisions are intentionally dormant while their usefulness and
                // correct granularity are reconsidered. Keep existing rows for upgrade safety, but
                // do not create more hidden decision state.
            }
            logger.LogInformation("Group filters synced in {Elapsed}ms for {Count} profile(s), provider {ProviderId}.", sw.ElapsedMilliseconds, activeLinks.Count, provider.ProviderId);
            sw.Restart();

            stage = "channels";
            await SyncProviderChannelsAsync(profileId, provider.ProviderId, fetchRun.FetchRunId, playlistResult.Channels, groupNameToId, now, cancellationToken);
            logger.LogInformation("Channels synced in {Elapsed}ms for provider {ProviderId}.", sw.ElapsedMilliseconds, provider.ProviderId);
            sw.Restart();

            stage = "pending-review";
            foreach (var link in activeLinks)
            {
                var isInitialProfileProviderSync = initialProfileProviderSyncProfileIds.Contains(link.ProfileId);
                await SyncPendingChannelReviewsAsync(link.ProfileId, provider.ProviderId, now, !isInitialProfileProviderSync, cancellationToken);
            }
            logger.LogInformation("Pending channel review sync completed in {Elapsed}ms for {Count} profile(s), provider {ProviderId}.", sw.ElapsedMilliseconds, activeLinks.Count, provider.ProviderId);
            sw.Restart();

            stage = "custom-group-sync";
            foreach (var link in activeLinks)
                await customGroupService.SyncPendingChannelReviewsAsync(link.ProfileId, provider.ProviderId, now, cancellationToken);
            await SharedGroupMaintenance.SyncLinkedChannelsAsync(db, provider.ProviderId, sharedGroupId: null, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Custom group sync completed in {Elapsed}ms for {Count} profile(s), provider {ProviderId}.", sw.ElapsedMilliseconds, activeLinks.Count, provider.ProviderId);
            sw.Restart();
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Snapshot refresh timed out during stage '{Stage}' for provider {ProviderId}.", stage, provider.ProviderId);
            throw;
        }

        fetchRun.FinishedUtc = DateTime.UtcNow;
        fetchRun.Status = "ok";
        fetchRun.ChannelCountSeen = playlistResult.Channels.Count;
        fetchRun.PlaylistBytes = (int)Math.Min(playlistResult.Bytes, int.MaxValue);
        fetchRun.XmltvBytes = (int)Math.Min(
            epg.Catalogues.Keys
                .Select(id => new FileInfo(Path.Combine(runtimePaths.DataDirectory, "epg-cache", $"{id}.xml")))
                .Sum(file => file.Exists ? file.Length : 0),
            int.MaxValue);

        // Committed with the fetch run, so health evidence can never disagree with the recorded outcome.
        notificationWriter.StageObservation(
            NotificationEvidenceKeys.ProviderFetch, NotificationSubjectKinds.Provider, provider.ProviderId,
            NotificationObservationOutcomes.Ok, fetchRun.FinishedUtc.Value);
        await db.SaveChangesAsync(cancellationToken);

        return (new ProviderSync(playlistResult.Channels, epg, activeLinks.Select(l => l.ProfileId).ToList()), null);
    }

    /// <summary>
    /// Builds and publishes one lineup for a profile from every provider bound to it, in the order of
    /// <see cref="ProfileProvider.Priority"/>.
    /// </summary>
    private async Task<(bool Succeeded, string? ErrorSummary, string? ChangeClass)> BuildProfileAsync(
        string profileId,
        IReadOnlyDictionary<string, ProviderSync> synced,
        CancellationToken cancellationToken)
    {
        var links = await db.ProfileProviders
            .AsNoTracking()
            .Include(x => x.Provider)
            .Where(x => x.ProfileId == profileId && x.Enabled && x.Provider.Enabled && x.Profile.Enabled)
            .ToListAsync(cancellationToken);

        if (links.Count == 0)
            return (false, null, null);

        var inputs = new List<ProfileInput>();
        foreach (var provider in InLineupOrder(links))
        {
            if (synced.TryGetValue(provider.ProviderId, out var sync))
            {
                inputs.Add(new ProfileInput(provider, sync.Channels, sync.Epg, FromCache: false));
            }
            else
            {
                inputs.Add(new ProfileInput(
                    provider,
                    await LoadCachedCatalogChannelsAsync(provider, cancellationToken),
                    await LoadCachedEpgAsync(provider, cancellationToken),
                    FromCache: true));
            }
        }

        logger.LogInformation("Building lineup for profile {ProfileId} from {ProviderCount} provider(s).", profileId, inputs.Count);
        return await BuildSnapshotFromDbAsync(profileId, inputs, cancellationToken);
    }

    private sealed record ProfileInput(
        Provider Provider,
        IReadOnlyList<ParsedProviderChannel> CatalogChannels,
        EpgData Epg,
        bool FromCache);

    /// <summary>
    /// Rebuilds VOD/series channels for build-only from persisted catalog data rather than an
    /// in-memory fetch result — build-only never fetches, so nothing in memory is guaranteed to
    /// survive a process restart between the last full fetch and this build.
    /// CatalogItem.StreamUrl carries VOD files directly. Series episodes come from one of two
    /// places depending on how the provider sourced them: Xtream series are rebuilt from
    /// XtreamSeriesCache's persisted get_series_info payload via the same URL convention
    /// XtreamLineupClient uses; M3U-native series (no Xtream series id — each playlist line was
    /// already a complete episode) are rebuilt from CatalogSeriesEpisode, which stores each
    /// episode's real StreamUrl directly since there's no provider-side convention to rebuild it
    /// from.
    /// </summary>
    private async Task<List<ParsedProviderChannel>> LoadCachedCatalogChannelsAsync(
        Provider provider, CancellationToken cancellationToken)
    {
        var result = new List<ParsedProviderChannel>();
        if (!provider.IncludeVod && !provider.IncludeSeries)
            return result;

        var contentTypes = new List<string>();
        if (provider.IncludeVod) contentTypes.Add("vod");
        if (provider.IncludeSeries) contentTypes.Add("series");

        var items = await db.CatalogItems
            .AsNoTracking()
            .Include(x => x.ProviderGroup)
            .Where(x => x.ProviderId == provider.ProviderId && x.Active && contentTypes.Contains(x.ContentType))
            .ToListAsync(cancellationToken);

        if (items.Count == 0)
            return result;

        foreach (var item in items)
        {
            if (item.ContentType != "vod" || string.IsNullOrWhiteSpace(item.StreamUrl))
                continue;

            result.Add(new ParsedProviderChannel
            {
                DisplayName = item.Title,
                TvgName = item.Title,
                LogoUrl = item.ArtworkUrl,
                StreamUrl = item.StreamUrl,
                GroupTitle = item.ProviderGroup.RawName,
            });
        }

        var seriesCatalogItems = items.Where(x => x.ContentType == "series").ToList();

        // Xtream series: reconstructed from XtreamSeriesCache via the credential-based URL
        // convention (only Xtream-capable providers ever produce an "id:{n}" key here).
        var xtreamSeriesItems = seriesCatalogItems
            .Select(x => (Item: x, SeriesId: ExtractProviderItemId(x.ProviderItemKey)))
            .Where(x => x.SeriesId.HasValue)
            .ToList();

        if (xtreamSeriesItems.Count > 0
            && fetcher.TryResolveXtreamCredentials(provider, out var baseUrl, out var username, out var password))
        {
            var seriesIds = xtreamSeriesItems.Select(x => x.SeriesId!.Value).ToList();
            var episodesBySeriesId = await db.XtreamSeriesCache
                .AsNoTracking()
                .Where(x => x.ProviderId == provider.ProviderId && seriesIds.Contains(x.SeriesId))
                .ToDictionaryAsync(x => x.SeriesId, x => x.EpisodesJson, cancellationToken);

            var changedCounts = new List<(string CatalogItemId, int EpisodeCount)>();
            foreach (var (item, seriesId) in xtreamSeriesItems)
            {
                if (!episodesBySeriesId.TryGetValue(seriesId!.Value, out var episodesJson) || string.IsNullOrEmpty(episodesJson))
                    continue;

                var groupTitle = item.ProviderGroup.RawName;
                var parsed = XtreamEpisodeParser.Parse(item.Title, episodesJson);
                if (parsed.Count != item.EpisodeCount)
                    changedCounts.Add((item.CatalogItemId, parsed.Count));

                foreach (var ep in parsed)
                {
                    var streamUrl = $"{baseUrl}/series/{Uri.EscapeDataString(username)}/{Uri.EscapeDataString(password)}/{ep.EpisodeId}.{ep.Extension}";
                    result.Add(new ParsedProviderChannel
                    {
                        DisplayName = ep.DisplayName,
                        TvgName = item.Title,
                        LogoUrl = item.ArtworkUrl,
                        StreamUrl = streamUrl,
                        GroupTitle = groupTitle,
                    });
                }
            }

            await UpdateEpisodeCountsAsync(changedCounts, cancellationToken);
        }

        // M3U-native series: no provider id, so nothing to rebuild a URL from — each episode's
        // real StreamUrl was persisted directly in CatalogSeriesEpisode instead.
        var m3uSeriesItems = seriesCatalogItems
            .Where(x => ExtractProviderItemId(x.ProviderItemKey) is null)
            .ToList();

        if (m3uSeriesItems.Count > 0)
        {
            var episodes = await db.CatalogSeriesEpisodes
                .AsNoTracking()
                .Where(x => x.ProviderId == provider.ProviderId && x.Active)
                .ToListAsync(cancellationToken);

            var episodesByItemKey = episodes
                .GroupBy(x => (x.ProviderGroupId, x.ProviderItemKey))
                .ToDictionary(g => g.Key, g => g.ToList());

            foreach (var item in m3uSeriesItems)
            {
                if (!episodesByItemKey.TryGetValue((item.ProviderGroupId, item.ProviderItemKey), out var itemEpisodes))
                    continue;

                var groupTitle = item.ProviderGroup.RawName;
                foreach (var ep in itemEpisodes)
                {
                    result.Add(new ParsedProviderChannel
                    {
                        DisplayName = ep.Title,
                        TvgName = item.Title,
                        LogoUrl = item.ArtworkUrl,
                        StreamUrl = ep.StreamUrl,
                        GroupTitle = groupTitle,
                    });
                }
            }
        }

        return result;
    }

    // Episodes expanded in the background arrive after the refresh that counted them.
    private async Task UpdateEpisodeCountsAsync(
        List<(string CatalogItemId, int EpisodeCount)> counts, CancellationToken cancellationToken)
    {
        if (counts.Count == 0)
            return;

        var connection = (SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var update = connection.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = "UPDATE catalog_items SET episode_count = $count WHERE catalog_item_id = $id";
        update.Parameters.Add("$count", SqliteType.Integer);
        update.Parameters.Add("$id", SqliteType.Text);
        foreach (var (id, count) in counts)
        {
            update.Parameters["$count"].Value = count;
            update.Parameters["$id"].Value = id;
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    // CatalogItem.ProviderItemKey is "id:{n}" for provider-native items (Xtream stream/series
    // ids) or "derived:{hash}" for M3U-only items with no stable provider id — only the former
    // maps back to the numeric series id XtreamSeriesCache is keyed by.
    private static int? ExtractProviderItemId(string providerItemKey)
    {
        const string prefix = "id:";
        if (!providerItemKey.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        return int.TryParse(providerItemKey.AsSpan(prefix.Length), out var id) ? id : null;
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    private async Task UpdateXtreamCapabilityAsync(Provider provider, CancellationToken cancellationToken)
    {
        var info = await fetcher.TryProbeXtreamAsync(provider, cancellationToken);
        var capable = info is not null;
        var newExpiry = info is not null ? info.ExpiresUtc : provider.PlaylistExpiresUtc;

        var capableChanged = capable != provider.XtreamDetectedCapable;
        var expiryChanged = newExpiry != provider.PlaylistExpiresUtc;
        if (!capableChanged && !expiryChanged)
            return;

        await db.Providers
            .Where(p => p.ProviderId == provider.ProviderId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(p => p.XtreamDetectedCapable, capable)
                .SetProperty(p => p.PlaylistExpiresUtc, newExpiry),
                CancellationToken.None);

        if (capableChanged)
        {
            if (capable)
                logger.LogInformation(
                    "Xtream API capability detected for provider {ProviderId} (expires: {Expires}, status: {Status}, maxConn: {MaxConn}).",
                    provider.ProviderId,
                    info!.ExpiresUtc?.ToString("yyyy-MM-dd") ?? "unknown",
                    info.Status ?? "unknown",
                    info.MaxConnections?.ToString() ?? "unknown");
            else
                logger.LogInformation("Xtream API capability no longer detected for provider {ProviderId}.", provider.ProviderId);
        }
    }

    private async Task<HashSet<string>> GetInitialProfileProviderSyncProfileIdsAsync(
        string providerId,
        IReadOnlyCollection<string> profileIds,
        CancellationToken cancellationToken)
    {
        if (profileIds.Count == 0)
            return [];

        var profileIdsWithExistingFilters = await db.ProfileGroupFilters
            .AsNoTracking()
            .Where(x => profileIds.Contains(x.ProfileId)
                        && x.ProviderGroup.ProviderId == providerId)
            .Select(x => x.ProfileId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var result = profileIds.ToHashSet(StringComparer.Ordinal);
        result.ExceptWith(profileIdsWithExistingFilters);
        return result;
    }

    private async Task UpdateXtreamExpiryAsync(Provider provider, XtreamAccountInfo? accountInfo, CancellationToken cancellationToken)
    {
        // Use AccountInfo carried from the lineup fetch; fall back to a dedicated probe only when not available.
        var info = accountInfo ?? await fetcher.TryProbeXtreamAsync(provider, cancellationToken);
        if (info is null || info.ExpiresUtc == provider.PlaylistExpiresUtc)
            return;

        await db.Providers
            .Where(p => p.ProviderId == provider.ProviderId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.PlaylistExpiresUtc, info.ExpiresUtc),
                CancellationToken.None);
    }

    internal sealed record LineupProvider(
        string ProviderId,
        bool IncludeVod,
        bool IncludeSeries,
        IReadOnlyList<ParsedProviderChannel> CatalogChannels);

    /// <summary>A published channel kept in the lineup by a backup, and the provider channel standing in for it.</summary>
    internal sealed record HeldChannel(ChannelIndexEntry Entry, string SourceProviderChannelId);

    internal sealed record LiveBuildInputs(
        List<ProviderSelection> Selections,
        List<HeldChannel> Held,
        List<SharedGroupLineup.Selection> Shared,
        bool AnythingIncluded);

    /// <summary>
    /// Everything <see cref="BuildLineup"/> needs for a profile, with providers in lineup order. The build
    /// and the mapping page's preview both use it, so the preview cannot disagree with what gets published.
    /// </summary>
    internal static async Task<LiveBuildInputs> LoadLiveBuildInputsAsync(
        ApplicationDbContext db,
        string profileId,
        IReadOnlyList<LineupProvider> providers,
        CancellationToken cancellationToken)
    {
        // Load structured event interest rules for this profile (profile-wide + group-scoped)
        var allInterestRules = await db.ProfileEventInterestRules
            .AsNoTracking()
            .Where(r => r.ProfileId == profileId && r.Enabled)
            .OrderBy(r => r.Priority)
            .ToListAsync(cancellationToken);

        var customGroups = await db.ProfileCustomGroups
            .AsNoTracking()
            .Include(x => x.Channels).ThenInclude(c => c.ProviderChannel)
            .Where(x => x.ProfileId == profileId
                        && x.Decision == LineupReviewSemantics.GroupDecisionInclude)
            .ToListAsync(cancellationToken);
        var contributing = providers.Select(x => x.ProviderId).ToHashSet(StringComparer.Ordinal);

        var selections = new List<ProviderSelection>(providers.Count);
        var anythingIncluded = false;

        foreach (var provider in providers)
        {
            var groupFilters = await db.ProfileGroupFilters
                .AsNoTracking()
                .Include(x => x.ProviderGroup)
                .Where(x => x.ProfileId == profileId
                            && x.ProviderGroup.ProviderId == provider.ProviderId
                            && (x.ProviderGroup.ContentType == "live" || x.ProviderGroup.ContentType == "mixed"))
                .ToListAsync(cancellationToken);

            // Keyed by raw name, which is only unique because group filters exist for live groups
            // alone — a name may now also exist as separate VOD/series rows. If catalog filtering
            // is ever added to this same table, this key must become (raw name, content type) or
            // it will throw on duplicates.
            var includedGroups = groupFilters
                .Where(f => LineupReviewSemantics.IsGroupIncluded(f.Decision))
                .ToDictionary(
                f => f.ProviderGroup.RawName,
                f =>
                {
                    // Include profile-wide rules + rules scoped to this specific group
                    var groupRules = allInterestRules
                        .Where(r => r.ProviderGroupId is null || r.ProviderGroupId == f.ProviderGroupId)
                        .Select(r => new InterestRuleConfig(r.MatchType, r.MatchValue, r.Action))
                        .ToList();

                    return new GroupFilterConfig(
                        f.ProfileGroupFilterId,
                        f.OutputName ?? f.ProviderGroup.RawName,
                        f.AutoNumStart,
                        f.AutoNumEnd,
                        f.SortOverride,
                        LineupReviewSemantics.NormalizeGroupMode(f.ChannelMode),
                        LineupReviewSemantics.NormalizeTrackingPolicy(f.TrackingPolicy),
                        f.TrackingKeywords,
                        groupRules) { Position = f.Position };
                },
                StringComparer.Ordinal);

            // Load per-channel overrides/state for all included filters.
            var includedFilterIds = includedGroups.Values
                .Select(g => g.ProfileGroupFilterId)
                .ToList();

            // Live channels come from the DB; VOD/series are not persisted there but sourced from the catalog.
            // A manual group only contributes the channels stored for it, matched by URL like the overrides
            // below. Reading the rest of a large provider would cost more than the build itself.
            var autoGroupNames = includedGroups
                .Where(x => x.Value.GroupMode != LineupReviewSemantics.GroupModeManualReview)
                .Select(x => x.Key)
                .ToList();
            var dbChannels = await db.ProviderChannels
                .AsNoTracking()
                .Where(x => x.ProviderId == provider.ProviderId && x.Active && x.ContentType == "live"
                            && (autoGroupNames.Contains(x.GroupTitle!)
                                || db.ProfileGroupChannelFilters
                                    .Where(f => f.ProfileGroupFilter.ProfileId == profileId)
                                    .Select(f => f.ProviderChannel.StreamUrl)
                                    .Contains(x.StreamUrl)))
                .ToListAsync(cancellationToken);

            var channels = dbChannels.Select(ch => ToBuildData(ch, ch.GroupTitle)).ToList();

            if (provider.IncludeVod || provider.IncludeSeries)
            {
                foreach (var ch in provider.CatalogChannels)
                {
                    if (string.IsNullOrWhiteSpace(ch.StreamUrl)) continue;
                    var contentType = LiveClassifier.ClassifyContent(ch.StreamUrl);
                    if ((contentType == "vod" && provider.IncludeVod) || (contentType == "series" && provider.IncludeSeries))
                        channels.Add(new ChannelBuildData(string.Empty, ch.ProviderChannelKey, ch.DisplayName, ch.StreamUrl, contentType, ch.GroupTitle, ch.TvgId, ch.TvgName, ch.LogoUrl));
                }
            }

            Dictionary<string, Dictionary<string, ChannelOverride>> channelOverridesByFilterId = [];
            if (includedFilterIds.Count > 0)
            {
                var channelFilters = await db.ProfileGroupChannelFilters
                    .AsNoTracking()
                    .Include(x => x.ProviderChannel)
                    .Where(x => includedFilterIds.Contains(x.ProfileGroupFilterId))
                    .ToListAsync(cancellationToken);

                channelOverridesByFilterId = channelFilters
                    .GroupBy(x => x.ProfileGroupFilterId)
                    .ToDictionary(
                        g => g.Key,
                        g => g
                            .Where(x => !string.IsNullOrWhiteSpace(x.ProviderChannel.StreamUrl))
                            .GroupBy(x => x.ProviderChannel.StreamUrl, StringComparer.Ordinal)
                            .ToDictionary(
                                sg => sg.Key!,
                                sg => sg.Select(x => new ChannelOverride(
                                    LineupReviewSemantics.NormalizeChannelState(x.State),
                                    x.DisplayNameOverride,
                                    x.OutputGroupName,
                                    x.ChannelNumber,
                                    x.TvgIdOverride)).First(),
                                StringComparer.Ordinal));
            }

            var includedNames = includedGroups.Keys.ToList();

            // Custom groups are numbered with the first provider, whichever provider a member is from.
            if (selections.Count == 0)
                AddCustomGroups(customGroups, contributing, channels, includedGroups, channelOverridesByFilterId);

            anythingIncluded |= includedGroups.Count > 0 || provider.IncludeVod || provider.IncludeSeries;
            selections.Add(new ProviderSelection(
                provider.ProviderId,
                includedGroups,
                SelectChannels(channels, includedGroups, channelOverridesByFilterId, provider.IncludeVod, provider.IncludeSeries),
                channels.Any(c => c.ContentType != "live" || (c.GroupTitle is not null && includedGroups.ContainsKey(c.GroupTitle)))
                    || await db.ProviderChannels.AnyAsync(
                        x => x.ProviderId == provider.ProviderId && x.Active && x.ContentType == "live" && includedNames.Contains(x.GroupTitle!),
                        cancellationToken)));
        }

        var held = await LoadHeldChannelsAsync(db, profileId, contributing, cancellationToken);

        var shared = await SharedGroupLineup.LoadAsync(db, profileId, contributing, cancellationToken);
        anythingIncluded |= shared.Any(x => x.Pending.Count > 0);

        return new LiveBuildInputs(selections, held, shared, anythingIncluded);
    }

    internal static List<ChannelIndexEntry> BuildLineup(LiveBuildInputs inputs, string profileId)
    {
        var (selections, held, shared, _) = inputs;

        // Every pinned number is reserved first, then providers are numbered one at a time, so the
        // first provider's numbers are the ones it would get on its own.
        var numbering = new NumberingState(selections
            .SelectMany(x => x.Pending)
            .Select(x => x.ExplicitNumber)
            .Concat(held.Select(x => x.Entry.TvgChno))
            .OfType<int>());

        var entries = selections
            .SelectMany(x => NumberChannels(x.Pending, x.IncludedGroups, profileId, x.ProviderId, numbering))
            .Concat(held.Select(x => x.Entry))
            .ToList();
        entries.AddRange(NumberSharedGroups(shared, entries, profileId, numbering));

        return GroupTogether(InGroupOrder(entries, selections, shared));
    }

    /// <summary>
    /// Shared groups are numbered after the profile's own mapping, so using one never changes a number the
    /// profile already had. A channel already listed under the same group name is not listed again.
    /// </summary>
    private static List<ChannelIndexEntry> NumberSharedGroups(
        IReadOnlyList<SharedGroupLineup.Selection> shared,
        IReadOnlyList<ChannelIndexEntry> own,
        string profileId,
        NumberingState numbering)
    {
        if (shared.Count == 0)
            return [];

        var listed = own.Select(x => (x.GroupTitle, x.ProviderChannelId)).ToHashSet();
        var groups = shared
            .Select(x => (Group: x, Pending: x.Pending.Where(c => listed.Add((x.Title, c.Channel.ProviderChannelId))).ToList()))
            .ToList();

        numbering.PlacedPinned.UnionWith(numbering.Assigned);
        numbering.Assigned.UnionWith(groups.SelectMany(x => x.Pending).Select(x => x.ExplicitNumber).OfType<int>());

        return groups
            .Select(x => (x.Group, Entries: NumberChannels(
                x.Pending, new Dictionary<string, GroupFilterConfig> { [x.Group.Title] = x.Group.Config }, profileId, null, numbering)))
            .ToList()
            .OrderBy(x => x.Group.Position)
            .SelectMany(x => x.Entries.OrderBy(e => x.Group.Order.TryGetValue(e.ProviderChannelId, out var place) ? place : int.MaxValue))
            .ToList();
    }

    // Groups nobody has placed follow the placed ones, in the order they were numbered.
    private static IEnumerable<ChannelIndexEntry> InGroupOrder(
        IReadOnlyList<ChannelIndexEntry> entries,
        IReadOnlyList<ProviderSelection> selections,
        IReadOnlyList<SharedGroupLineup.Selection> shared)
    {
        var positions = selections
            .SelectMany(x => x.IncludedGroups.Values)
            .Where(x => x.Position.HasValue)
            .Select(x => (Title: x.OutputName, Position: x.Position!.Value))
            .Concat(shared.Select(x => (x.Title, x.Position)))
            .GroupBy(x => x.Title, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.Min(g => g.Position), StringComparer.Ordinal);

        return positions.Count == 0
            ? entries
            : entries.OrderBy(x => positions.TryGetValue(x.GroupTitle ?? string.Empty, out var position) ? position : int.MaxValue);
    }

    /// <summary>The order providers appear in a combined lineup.</summary>
    internal static IEnumerable<Provider> InLineupOrder(IEnumerable<ProfileProvider> links) =>
        ProfileProviderLinks.InOrder(links).Select(x => x.Provider);

    private async Task<(bool Succeeded, string? ErrorSummary, string? ChangeClass)> BuildSnapshotFromDbAsync(
        string profileId,
        IReadOnlyList<ProfileInput> inputs,
        CancellationToken cancellationToken)
    {
        // Load the current active snapshot for this profile so we can classify the change
        var prevSnapshot = await db.Snapshots
            .AsNoTracking()
            .Where(s => s.ProfileId == profileId && s.Status == "active")
            .OrderByDescending(s => s.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        var catalog = await CatalogSelection.LoadAsync(db, profileId, cancellationToken);
        var lineup = await LoadLiveBuildInputsAsync(
            db,
            profileId,
            inputs.Select(x => catalog.Apply(x.Provider, x.CatalogChannels)).ToList(),
            cancellationToken);
        var (selections, held, shared, anythingIncluded) = lineup;
        var channelIndex = BuildLineup(lineup, profileId);

        // An empty lineup is published only when it is empty because nothing is included.
        if (channelIndex.Count == 0 && anythingIncluded && prevSnapshot is { ChannelCountPublished: > 0 }
            && !selections.Any(x => x.HasCandidates))
        {
            const string summary = "The lineup would have been empty, so the last published lineup was kept.";
            logger.LogWarning("Profile {ProfileId}: {Summary}", profileId, summary);
            await PublishSystemEventBestEffortAsync(
                SystemEventSeverity.Warning,
                SystemEventTypes.LineupEmptyHeld,
                "An empty lineup was not published",
                "No provider had any channels for the groups this profile includes. The last published lineup is still being served.");
            return (false, summary, ChangeClasses.None);
        }

        await PublishedChannelIdentity.ApplyAsync(
            db, profileId, channelIndex, prevSnapshot?.ChannelIndexPath, inputs.Any(x => x.FromCache), DateTime.UtcNow, cancellationToken);
        await XtreamIdReservations.UpdateAsync(
            db, profileId, channelIndex, prevSnapshot?.ChannelIndexPath, cancellationToken);

        // A shared group's channel that plays from a backup needs that backup's guide, as a held channel does.
        var standins = shared
            .SelectMany(x => x.Standins.Select(s => (Placement: PublishedChannelIdentity.CustomGroupPlacement(x.SharedGroupId), Own: s.Key, Source: s.Value)))
            .ToDictionary(x => (x.Placement, x.Own), x => x.Source);
        if (standins.Count > 0)
        {
            held = [.. held, .. channelIndex
                .Where(x => x.PlacementKey is not null && standins.ContainsKey((x.PlacementKey, x.ProviderChannelId)))
                .Select(x => new HeldChannel(x, standins[(x.PlacementKey!, x.ProviderChannelId)]))];
        }

        var xmltvContent = await CompileProfileGuideAsync(profileId, inputs, held, channelIndex, cancellationToken);

        // Write snapshot files
        var snapshotId = Guid.NewGuid().ToString();
        var snapshotDir = GetSnapshotDir(snapshotId);
        Directory.CreateDirectory(snapshotDir);

        var channelIndexPath = Path.Combine(snapshotDir, "channel_index.ndjson");
        var channelIndexIdxPath = Path.Combine(snapshotDir, "channel_index.idx");
        var xmltvPath = Path.Combine(snapshotDir, "guide.xml");

        await ChannelIndexStore.WriteAsync(channelIndexPath, channelIndexIdxPath, channelIndex, cancellationToken);
        await PublishedLiveChannelStore.WriteAsync(channelIndexPath, channelIndex, cancellationToken);
        await File.WriteAllTextAsync(xmltvPath, xmltvContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);

        int liveCount = 0, vodCount = 0;
        var seriesNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in channelIndex)
        {
            switch (LiveClassifier.ClassifyContent(e.StreamUrl))
            {
                case "vod": vodCount++; break;
                case "series": seriesNames.Add(ExtractSeriesName(e.DisplayName)); break;
                default: liveCount++; break;
            }
        }
        int seriesCount = seriesNames.Count;

        // Classify the change against the previous active snapshot
        var changeClass = await SnapshotChangeClassifier.ClassifyAsync(prevSnapshot, channelIndexPath, xmltvPath, cancellationToken);

        if (prevSnapshot is not null && changeClass == ChangeClasses.None)
        {
            try
            {
                if (Directory.Exists(snapshotDir))
                    Directory.Delete(snapshotDir, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete no-op snapshot directory {Dir}.", snapshotDir);
            }

            // The first build after an upgrade changes nothing published but still has keys to store.
            await db.SaveChangesAsync(cancellationToken);

            // A snapshot kept from an earlier release has no live channel list yet.
            if (File.Exists(prevSnapshot.ChannelIndexPath) && !PublishedLiveChannelStore.Exists(prevSnapshot.ChannelIndexPath))
                await PublishedLiveChannelStore.WriteAsync(prevSnapshot.ChannelIndexPath, channelIndex, cancellationToken);

            logger.LogInformation(
                "No published change detected for profile {ProfileId} — keeping existing active snapshot {SnapshotId}.",
                profileId, prevSnapshot.SnapshotId);

            return (true, null, changeClass);
        }

        var snapshot = new Snapshot
        {
            SnapshotId = snapshotId,
            ProfileId = profileId,
            CreatedUtc = DateTime.UtcNow,
            Status = "staged",
            PlaylistPath = string.Empty,
            XmltvPath = xmltvPath,
            ChannelIndexPath = channelIndexPath,
            StatusJsonPath = string.Empty,
            ChannelCountPublished = channelIndex.Count,
            LiveChannelCount = liveCount,
            VodChannelCount = vodCount,
            SeriesChannelCount = seriesCount,
            ChangeClass = changeClass,
        };
        db.Snapshots.Add(snapshot);
        await db.SaveChangesAsync(cancellationToken);

        var lineupDeltas = await ComputeLineupMetricDeltasAsync(prevSnapshot, channelIndex, cancellationToken);

        // Captured in the same commit that publishes the lineup, under the policy in force at that moment, and identified by
        // the snapshot so a retry of anything downstream can never announce it twice.
        if (changeClass == ChangeClasses.Breaking)
        {
            var profileName = await db.Profiles.AsNoTracking().Where(p => p.ProfileId == profileId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken) ?? "a profile";
            await notificationWriter.StageOneTimeAsync(new OneTimeNotification(
                NotificationKeys.LineupBreakingChange,
                $"{NotificationKeys.LineupBreakingChange}:{snapshotId}",
                "Warning",
                $"Large lineup change for '{profileName}'",
                $"More than 20% of the channels in '{profileName}' changed in the latest publication " +
                $"({lineupDeltas.Added} added, {lineupDeltas.Removed} removed, {lineupDeltas.Renamed} renamed). " +
                "Connected clients may need a lineup refresh or rescan.",
                profileName, "/profiles", DateTime.UtcNow), cancellationToken);
        }

        await PromoteSnapshotAsync(snapshot, profileId, cancellationToken);
        await PurgeOldSnapshotsAsync(profileId, cancellationToken);
        metrics?.RecordLineupPublish(
            profileId,
            lineupDeltas.Added,
            lineupDeltas.Removed,
            lineupDeltas.Renamed,
            lineupDeltas.MappingChanges);

        using var snapshotScope = logger.BeginScope(new Dictionary<string, object> { ["EventType"] = "Snapshot" });
        logger.LogInformation(
            "Snapshot {SnapshotId} promoted to active — {ChannelCount} channels, change={ChangeClass}.",
            snapshotId, channelIndex.Count, changeClass ?? "first_run");

        return (true, null, changeClass);
    }

    internal sealed record ProviderSelection(
        string ProviderId,
        IReadOnlyDictionary<string, GroupFilterConfig> IncludedGroups,
        List<PendingChannel> Pending,
        bool HasCandidates);

    internal static ChannelBuildData ToBuildData(ProviderChannel ch, string? groupTitle) => new(
        ch.ProviderChannelId,
        ch.ProviderChannelKey,
        ch.DisplayName,
        ch.StreamUrl,
        ch.ContentType,
        groupTitle,
        ch.TvgId,
        ch.TvgName,
        ch.LogoUrl,
        ch.IsEvent,
        ch.IsPlaceholder,
        ch.EventContentKey,
        ch.EventTitle,
        ch.EventSport,
        ch.EventLeague,
        ch.EventParticipantsJson,
        ch.ProviderId);

    private static void AddCustomGroups(
        IReadOnlyList<ProfileCustomGroup> customGroups,
        IReadOnlySet<string> contributing,
        List<ChannelBuildData> channels,
        Dictionary<string, GroupFilterConfig> includedGroups,
        Dictionary<string, Dictionary<string, ChannelOverride>> channelOverridesByFilterId)
    {
        foreach (var cg in customGroups)
        {
            var cgKey = CustomGroupKeyPrefix + cg.CustomGroupId;
            includedGroups[cgKey] = new GroupFilterConfig(
                cg.CustomGroupId,
                cg.Name,
                cg.AutoNumStart,
                cg.AutoNumEnd,
                cg.SortOverride,
                LineupReviewSemantics.NormalizeGroupMode(cg.ChannelMode),
                LineupReviewSemantics.NormalizeTrackingPolicy(cg.TrackingPolicy),
                cg.TrackingKeywords) { Position = cg.Position };

            var overrideMap = new Dictionary<string, ChannelOverride>(StringComparer.Ordinal);
            var added = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in cg.Channels)
            {
                var ch = row.ProviderChannel;
                if (string.IsNullOrWhiteSpace(ch.StreamUrl) || !contributing.Contains(ch.ProviderId))
                    continue;

                overrideMap[ch.StreamUrl] = new ChannelOverride(
                    LineupReviewSemantics.NormalizeChannelState(row.State),
                    row.DisplayNameOverride,
                    null,
                    row.ChannelNumber,
                    row.TvgIdOverride);

                // Inject the provider channel as a build-data entry keyed under the custom group name
                if (added.Add(ch.ProviderChannelId))
                    channels.Add(ToBuildData(ch, cgKey));
            }

            channelOverridesByFilterId[cg.CustomGroupId] = overrideMap;
        }
    }

    // Providers that use the same output group name share that group. A lineup from one provider is
    // already contiguous, so its order is unchanged.
    private static List<ChannelIndexEntry> GroupTogether(IEnumerable<ChannelIndexEntry> entries) =>
        entries.GroupBy(x => x.GroupTitle, StringComparer.Ordinal).SelectMany(x => x).ToList();

    /// <summary>
    /// Published channels whose own provider channel is not in this build (provider disabled, unbound
    /// or deleted) but which have a source that is. They keep the name, number, group and guide ID they
    /// were last published with.
    /// </summary>
    private static async Task<List<HeldChannel>> LoadHeldChannelsAsync(
        ApplicationDbContext db,
        string profileId,
        IReadOnlySet<string> contributing,
        CancellationToken cancellationToken)
    {
        var rows = await db.CanonicalChannels
            .AsNoTracking()
            .Include(x => x.StreamKeys)
            .Include(x => x.ChannelSources).ThenInclude(x => x.ProviderChannel)
            .Where(x => x.ProfileId == profileId && x.Enabled && x.OriginProviderChannelId != null && x.ChannelSources.Any())
            .ToListAsync(cancellationToken);

        var originIds = rows.Select(x => x.OriginProviderChannelId!).ToList();
        var providerIds = contributing.ToList();
        var liveChannelIds = (await db.ProviderChannels
            .AsNoTracking()
            .Where(x => originIds.Contains(x.ProviderChannelId) && x.Active && x.ContentType == "live" && providerIds.Contains(x.ProviderId))
            .Select(x => x.ProviderChannelId)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        // A group this profile excluded stays excluded, backup or not.
        var excludedOrigins = (await db.ProviderChannels
            .AsNoTracking()
            .Where(x => originIds.Contains(x.ProviderChannelId)
                        && db.ProfileGroupFilters.Any(f => f.ProfileId == profileId
                                                           && f.ProviderGroupId == x.ProviderGroupId
                                                           && f.Decision == "exclude"))
            .Select(x => x.ProviderChannelId)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var held = new List<HeldChannel>();
        foreach (var row in rows.OrderBy(x => x.ChannelNumber ?? int.MaxValue).ThenBy(x => x.DisplayName, StringComparer.Ordinal))
        {
            if (liveChannelIds.Contains(row.OriginProviderChannelId!)
                || (row.PlacementKey == PublishedChannelIdentity.LineupPlacement && excludedOrigins.Contains(row.OriginProviderChannelId!))
                || row.StreamKeys.FirstOrDefault() is not { } key)
                continue;

            var source = row.ChannelSources
                .Where(x => x.Enabled && x.ProviderChannel.Active && contributing.Contains(x.ProviderId))
                .OrderBy(x => x.Priority)
                .FirstOrDefault();
            if (source is null)
                continue;

            held.Add(new HeldChannel(new ChannelIndexEntry(
                StreamKey: key.Value,
                DisplayName: row.DisplayName,
                TvgId: row.TvgId,
                TvgName: row.DisplayName,
                LogoUrl: row.LogoUrl,
                GroupTitle: row.GroupName,
                TvgChno: row.ChannelNumber,
                ProviderChannelId: row.OriginProviderChannelId!,
                StreamUrl: source.ProviderChannel.StreamUrl,
                ProviderId: source.ProviderId,
                ChannelId: row.ChannelId,
                PlacementKey: row.PlacementKey), source.ProviderChannelId));
        }

        return held;
    }

    private async Task<string> CompileProfileGuideAsync(
        string profileId,
        IReadOnlyList<ProfileInput> inputs,
        IReadOnlyList<HeldChannel> held,
        IReadOnlyList<ChannelIndexEntry> lineup,
        CancellationToken cancellationToken)
    {
        // A held channel's guide comes from the provider channel standing in for it.
        var lineupChannelIds = lineup.Select(x => x.ProviderChannelId)
            .Concat(held.Select(x => x.SourceProviderChannelId))
            .Where(x => !string.IsNullOrEmpty(x))
            .ToHashSet(StringComparer.Ordinal);

        var guides = new List<string>();
        foreach (var input in inputs)
        {
            guides.Add(await CompileEpgAsync(
                input.Provider, profileId, input.Epg,
                held.Where(x => x.Entry.ProviderId == input.Provider.ProviderId).ToList(), lineupChannelIds,
                keepOnlyOwnChannels: inputs.Count > 1 || held.Count > 0, Stopwatch.StartNew(), cancellationToken));
        }

        // The backup may have no guide for a held channel, so what was last published for it comes last.
        var heldIds = held.Select(x => x.Entry.TvgId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (heldIds.Count > 0
            && await GetPreviousActiveXmltvPathAsync(profileId, cancellationToken) is { } previous
            && File.Exists(previous))
        {
            guides.Add(XmltvMerger.Filter(await File.ReadAllTextAsync(previous, cancellationToken), heldIds));
        }

        return guides.Count == 1 ? guides[0] : XmltvMerger.Merge(guides);
    }

    internal const int OverflowRangeStart = 9000;

    private static readonly Regex SeriesNameRegex =
        new(@"^(.*?)\s+[Ss](\d{1,2})[\s\-]*[Ee]?(\d+)", RegexOptions.Compiled);

    private static string ExtractSeriesName(string displayName)
    {
        var m = SeriesNameRegex.Match(displayName);
        return m.Success ? m.Groups[1].Value.Trim() : displayName;
    }

    internal static List<ChannelIndexEntry> BuildChannelIndex(
        IReadOnlyList<ChannelBuildData> channels,
        string profileId,
        IReadOnlyDictionary<string, GroupFilterConfig> includedGroups,
        IReadOnlyDictionary<string, Dictionary<string, ChannelOverride>> channelOverridesByFilterId,
        bool includeVod,
        bool includeSeries,
        string? providerId = null)
    {
        var pending = SelectChannels(channels, includedGroups, channelOverridesByFilterId, includeVod, includeSeries);
        var numbering = new NumberingState(pending.Select(x => x.ExplicitNumber).OfType<int>());
        return NumberChannels(pending, includedGroups, profileId, providerId, numbering);
    }

    internal sealed record PendingChannel(
        string OutputGroup,
        ChannelBuildData Channel,
        int? ExplicitNumber,
        string? TvgIdOverride,
        string? DisplayNameOverride);

    /// <summary>Numbers already taken, shared by every provider in one lineup.</summary>
    private sealed class NumberingState(IEnumerable<int> pinnedNumbers)
    {
        // Seeded with every pinned number so auto-assignment skips them regardless of which group
        // they belong to.
        public HashSet<int> Assigned { get; } = [.. pinnedNumbers];

        // Pinned numbers as they're actually placed into the result, so a second channel pinned to
        // a number that's already been placed gets caught even though both numbers were in the seed.
        public HashSet<int> PlacedPinned { get; } = [];

        public int NextOverflow { get; set; } = OverflowRangeStart;
    }

    private static List<PendingChannel> SelectChannels(
        IReadOnlyList<ChannelBuildData> channels,
        IReadOnlyDictionary<string, GroupFilterConfig> includedGroups,
        IReadOnlyDictionary<string, Dictionary<string, ChannelOverride>> channelOverridesByFilterId,
        bool includeVod,
        bool includeSeries)
    {
        // No included live groups and no VOD/series passthrough enabled.
        if (includedGroups.Count == 0 && !includeVod && !includeSeries)
            return [];

        var pending = new List<PendingChannel>();

        foreach (var channel in channels.Where(x => !string.IsNullOrWhiteSpace(x.StreamUrl)))
        {
            var contentType = channel.ContentType switch
            {
                "vod" => "vod",
                "series" => "series",
                _ => "live",
            };

            var groupName = channel.GroupTitle;
            var hasGroup = !string.IsNullOrWhiteSpace(groupName);

            // Catalog content bypasses live channel mapping. CatalogSelection has already applied the profile's choice.
            if (contentType == "vod" || contentType == "series")
            {
                if ((contentType == "vod" && !includeVod) || (contentType == "series" && !includeSeries))
                    continue;

                pending.Add(new PendingChannel(CatalogGroupTitle(groupName, contentType)!, channel, null, null, null));
                continue;
            }

            if (!hasGroup || !includedGroups.TryGetValue(groupName!, out var filter))
                continue;

            channelOverridesByFilterId.TryGetValue(filter.ProfileGroupFilterId, out var overrides);
            ChannelOverride? ov = null;
            var hasOverride = overrides is not null
                              && overrides.TryGetValue(channel.StreamUrl ?? string.Empty, out ov);

            if (!ShouldIncludeLiveChannel(channel, filter, hasOverride, ov))
                continue;

            var effectiveGroup = hasOverride && ov is not null && !string.IsNullOrWhiteSpace(ov.OutputGroupName)
                ? ov.OutputGroupName
                : filter.OutputName;
            var effectiveNumber = hasOverride && ov is not null ? ov.ChannelNumber : null;
            var effectiveTvgId = hasOverride && ov is not null ? ov.TvgIdOverride : null;
            var effectiveDisplayName = hasOverride && ov is not null ? ov.DisplayNameOverride : null;

            pending.Add(new PendingChannel(effectiveGroup, channel, effectiveNumber, effectiveTvgId, effectiveDisplayName));
        }

        return pending;
    }

    private static List<ChannelIndexEntry> NumberChannels(
        IReadOnlyList<PendingChannel> pending,
        IReadOnlyDictionary<string, GroupFilterConfig> includedGroups,
        string profileId,
        string? providerId,
        NumberingState numbering)
    {
        var result = new List<ChannelIndexEntry>();
        var assignedNumbers = numbering.Assigned;
        var placedPinnedNumbers = numbering.PlacedPinned;
        var nextOverflow = numbering.NextOverflow;

        // Evaluate output groups in SortOverride order (nulls last), then alphabetical.
        // This determines which group "wins" early numbers when ranges overlap.
        var byOutputGroup = pending
            .GroupBy(x => x.OutputGroup, StringComparer.Ordinal)
            .Select(g =>
            {
                var minSort = includedGroups.Values
                    .Where(f => string.Equals(f.OutputName, g.Key, StringComparison.Ordinal))
                    .Select(f => f.SortOverride)
                    .Where(s => s.HasValue)
                    .Select(s => s!.Value)
                    .DefaultIfEmpty(int.MaxValue)
                    .Min();
                return (Group: g, SortKey: minSort);
            })
            .OrderBy(x => x.SortKey)
            .ThenBy(x => x.Group.Key, StringComparer.Ordinal)
            .Select(x => x.Group);

        foreach (var group in byOutputGroup)
        {
            var outputName = group.Key;

            var parentFilter = includedGroups.Values
                .Where(f => string.Equals(f.OutputName, outputName, StringComparison.Ordinal))
                // A member added to a combined group later has no start number of its own.
                .OrderBy(f => f.AutoNumStart ?? int.MaxValue)
                .FirstOrDefault();

            var withNum = group
                .Where(x => x.ExplicitNumber.HasValue)
                .OrderBy(x => x.ExplicitNumber!.Value)
                .ToList();

            var withoutNum = group
                .Where(x => !x.ExplicitNumber.HasValue)
                .OrderBy(x => x.Channel.DisplayName, StringComparer.Ordinal)
                .ThenBy(x => x.Channel.StreamUrl, StringComparer.Ordinal)
                .ToList();

            foreach (var (_, channel, num, tvgIdOverride, displayNameOverride) in withNum)
            {
                var pinnedNum = num!.Value;

                // Two different channels can end up pinned to the same number — stale
                // client-side auto-numbering, edits made in a group nobody opened this
                // session, etc. The build must never ship a duplicate: the first channel
                // placed keeps its pin, later collisions fall through to the overflow range,
                // the same way an exhausted auto-number range is handled below.
                if (!placedPinnedNumbers.Add(pinnedNum))
                {
                    while (assignedNumbers.Contains(nextOverflow) || placedPinnedNumbers.Contains(nextOverflow))
                        nextOverflow++;
                    pinnedNum = nextOverflow;
                    assignedNumbers.Add(pinnedNum);
                    placedPinnedNumbers.Add(pinnedNum);
                    nextOverflow++;
                }

                result.Add(BuildEntry(channel, outputName, pinnedNum, profileId, providerId, tvgIdOverride, displayNameOverride));
            }

            int? nextNum = parentFilter?.AutoNumStart;
            int? maxNum = parentFilter?.AutoNumEnd;
            bool hasRange = nextNum.HasValue;

            foreach (var (_, channel, _, tvgIdOverride, displayNameOverride) in withoutNum)
            {
                int? assignedNum = null;

                // Movies and series can share a live group's name. They must not use up its channel numbers.
                if (channel.ContentType is "vod" or "series")
                {
                    result.Add(BuildEntry(channel, outputName, null, profileId, providerId, tvgIdOverride, displayNameOverride));
                    continue;
                }

                if (nextNum.HasValue)
                {
                    // Skip numbers already claimed by pinned channels or earlier auto-assignments.
                    while (nextNum.HasValue && assignedNumbers.Contains(nextNum.Value))
                    {
                        nextNum++;
                        if (maxNum.HasValue && nextNum > maxNum)
                        {
                            nextNum = null;
                            break;
                        }
                    }

                    if (nextNum.HasValue)
                    {
                        assignedNum = nextNum.Value;
                        assignedNumbers.Add(nextNum.Value);
                        nextNum++;
                        if (maxNum.HasValue && nextNum > maxNum)
                            nextNum = null;
                    }
                }

                // Range was configured but is exhausted — place in overflow rather than
                // silently dropping the channel number.
                if (assignedNum is null && hasRange)
                {
                    while (assignedNumbers.Contains(nextOverflow))
                        nextOverflow++;
                    assignedNum = nextOverflow;
                    assignedNumbers.Add(nextOverflow);
                    nextOverflow++;
                }

                result.Add(BuildEntry(channel, outputName, assignedNum, profileId, providerId, tvgIdOverride, displayNameOverride));
            }
        }

        numbering.NextOverflow = nextOverflow;
        return result;
    }

    private static bool ShouldIncludeLiveChannel(
        ChannelBuildData channel,
        GroupFilterConfig filter,
        bool hasOverride,
        ChannelOverride? ov)
    {
        if (channel.IsPlaceholder)
            return false;

        if (hasOverride && ov is not null && ov.State == LineupReviewSemantics.ChannelStateExcluded)
            return false;

        if (filter.GroupMode == LineupReviewSemantics.GroupModeManualReview)
            return hasOverride && ov is not null && ov.State == LineupReviewSemantics.ChannelStateIncluded;

        // Explicit include always wins in auto-update mode.
        if (hasOverride && ov is not null && ov.State == LineupReviewSemantics.ChannelStateIncluded)
            return true;

        // Pending channels in auto-update mode are not yet approved — exclude.
        if (hasOverride && ov is not null && ov.State == LineupReviewSemantics.ChannelStatePending)
            return false;

        // Non-event channels preserve the existing auto-update behavior.
        if (!channel.IsEvent && string.IsNullOrWhiteSpace(channel.EventContentKey))
            return true;

        if (LineupReviewSemantics.ShouldAutoAddAll(filter.TrackingPolicy))
            return true;

        if (LineupReviewSemantics.ShouldAutoAddPopulated(filter.TrackingPolicy))
            return !string.IsNullOrWhiteSpace(channel.EventContentKey);

        if (LineupReviewSemantics.ShouldAutoAddMatching(filter.TrackingPolicy))
        {
            // First check structured interest rules (suppress takes precedence, then auto_add)
            if (filter.InterestRules is { Count: > 0 })
            {
                string?[] candidateTexts = [channel.DisplayName, channel.GroupTitle, channel.EventContentKey, channel.EventTitle, channel.EventSport, channel.EventLeague, channel.EventParticipantsJson];
                foreach (var rule in filter.InterestRules)
                {
                    if (!LineupReviewSemantics.InterestRuleMatches(rule.MatchValue, candidateTexts))
                        continue;

                    if (rule.Action == LineupReviewSemantics.InterestActionSuppress)
                        return false;
                    if (rule.Action == LineupReviewSemantics.InterestActionAutoAdd)
                        return true;
                    // notify — surface but don't auto-add
                }
            }

            // Fall back to free-text keyword matching
            return LineupReviewSemantics.MatchesTrackingKeywords(
                filter.TrackingKeywords,
                channel.DisplayName,
                channel.GroupTitle,
                channel.EventContentKey);
        }

        // Event channels with review/notify policies are intentionally not auto-added.
        return false;
    }

    private static ChannelIndexEntry BuildEntry(
        ChannelBuildData channel,
        string? groupTitle,
        int? tvgChno,
        string profileId,
        string? providerId,
        string? tvgIdOverride = null,
        string? displayNameOverride = null)
    {
        // Include stream URL + display/group context to avoid collapsing distinct items
        // that share tvg-id/URL across multiple provider groups.
        var stableKey = !string.IsNullOrWhiteSpace(channel.ProviderChannelKey)
            ? $"{channel.ProviderChannelKey}\u001f{channel.StreamUrl}\u001f{groupTitle}\u001f{channel.DisplayName}"
            : $"{channel.DisplayName}\u001f{channel.StreamUrl}\u001f{groupTitle}";

        return new ChannelIndexEntry(
            StreamKey: DeriveStreamKey(stableKey, profileId),
            DisplayName: string.IsNullOrWhiteSpace(displayNameOverride) ? channel.DisplayName : displayNameOverride,
            TvgId: string.IsNullOrWhiteSpace(tvgIdOverride) ? channel.TvgId : tvgIdOverride,
            TvgName: channel.TvgName,
            LogoUrl: channel.LogoUrl,
            GroupTitle: groupTitle,
            TvgChno: tvgChno,
            ProviderChannelId: channel.ProviderChannelId,
            StreamUrl: channel.StreamUrl!,
            ProviderId: channel.ProviderId ?? providerId,
            PlacementKey: PlacementKeyFor(channel));
    }

    private static string? PlacementKeyFor(ChannelBuildData channel)
    {
        if (string.IsNullOrEmpty(channel.ProviderChannelId))
            return null;

        return channel.GroupTitle?.StartsWith(CustomGroupKeyPrefix, StringComparison.Ordinal) == true
            ? PublishedChannelIdentity.CustomGroupPlacement(channel.GroupTitle[CustomGroupKeyPrefix.Length..])
            : PublishedChannelIdentity.LineupPlacement;
    }

    // -------------------------------------------------------------------------
    // EPG cadence predicate (internal for unit testing)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns <c>true</c> when the cached EPG data for a source is still fresh and the
    /// network fetch can be skipped.  The cache is fresh when the time since the last
    /// successful fetch is less than <paramref name="intervalHours"/>.
    /// </summary>
    internal static bool IsEpgCacheFresh(DateTime? lastSuccessUtc, int intervalHours, DateTimeOffset utcNow)
        => EpgCheckSchedule.IsCacheFresh(lastSuccessUtc, intervalHours, utcNow);

    // -------------------------------------------------------------------------
    // EPG fetch + compile
    // -------------------------------------------------------------------------

    private static readonly string EmptyXmltvDocument =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv generator-info-name=\"M3Undle\"></tv>";

    private async Task<EpgData> FetchEpgAsync(
        Provider provider,
        Stopwatch sw,
        int? globalIntervalHours,
        CancellationToken cancellationToken)
    {
        var sources = await GetEnabledEpgSourcesAsync(provider, cancellationToken);

        if (sources.Count == 0)
        {
            logger.LogDebug("No EPG sources configured for provider {ProviderId} — using empty guide.", provider.ProviderId);
            return new EpgData(sources, new Dictionary<string, EpgCatalogue>(), null);
        }

        sw.Restart();
        var epgCacheDir = Path.Combine(runtimePaths.DataDirectory, "epg-cache");

        // Fetch all sources in parallel (soft-fail per source)
        var fetchTasks = sources.Select(async source =>
        {
            var utcNow = timeProvider.GetUtcNow();
            var startedUtc = utcNow.UtcDateTime;
            var cacheFile = Path.Combine(epgCacheDir, $"{source.EpgSourceId}.xml");

            // Per-source cadence check: skip network fetch if still fresh
            var effectiveInterval = source.RefreshIntervalHours ?? globalIntervalHours;
            if (effectiveInterval.HasValue
                && IsEpgCacheFresh(source.LastSuccessUtc, effectiveInterval.Value, utcNow)
                && File.Exists(cacheFile))
            {
                logger.LogDebug(
                    "EPG source {EpgSourceId} ({Name}): cadence not elapsed ({H}h since last success {Last:u}) — using cached data.",
                    source.EpgSourceId, source.Name, effectiveInterval.Value, source.LastSuccessUtc!.Value);
                var cachedXml = await File.ReadAllTextAsync(cacheFile, cancellationToken);
                var cachedResult = EpgSourceFetcher.FetchResult.CacheReused(source.ETag, source.LastModifiedUtc);
                return (Source: source, Result: cachedResult, Xml: (string?)cachedXml, StartedUtc: startedUtc);
            }

            var (result, xml) = await epgSourceFetcher.FetchAsync(source, provider, cacheFile, cancellationToken);
            return (Source: source, Result: result, Xml: xml, StartedUtc: startedUtc);
        }).ToList();

        var fetchResults = await Task.WhenAll(fetchTasks);
        logger.LogInformation("EPG sources fetched in {Elapsed}ms ({Count} sources).", sw.ElapsedMilliseconds, sources.Count);
        sw.Restart();

        // Parse each source into a catalogue
        var catalogues = new Dictionary<string, EpgCatalogue>(StringComparer.Ordinal);
        foreach (var (source, result, xml, startedUtc) in fetchResults)
        {
            var catalogue = string.IsNullOrWhiteSpace(xml)
                ? EpgCatalogue.Empty(source.EpgSourceId)
                : xmltvParser.Parse(source.EpgSourceId, xml);

            catalogues[source.EpgSourceId] = catalogue;

            await epgOutcomeRecorder.RecordAsync(source, result, catalogue, startedUtc, cancellationToken);

            // Upsert source channels discovered from XMLTV
            await epgOutcomeRecorder.StageSourceChannelsAsync(source.EpgSourceId, catalogue.Channels, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);

        return new EpgData(sources, catalogues, fetchResults.Any(x => x.Result.Status is "ok" or "not_modified" or "cache_reused"));
    }

    /// <summary>
    /// Loads a provider's guide data for a build that did not refresh it. Cached sources remain
    /// cache-only, but a source without a cache file is fetched once so a newly added source can
    /// contribute to a build-only publish. This does not refresh the provider playlist.
    /// </summary>
    private async Task<EpgData> LoadCachedEpgAsync(
        Provider provider,
        CancellationToken cancellationToken)
    {
        var sources = await GetEnabledEpgSourcesAsync(provider, cancellationToken);
        if (sources.Count == 0)
        {
            logger.LogDebug("No EPG sources configured for provider {ProviderId} — using empty guide.", provider.ProviderId);
            return new EpgData(sources, new Dictionary<string, EpgCatalogue>(), null);
        }

        var epgCacheDir = Path.Combine(runtimePaths.DataDirectory, "epg-cache");
        var catalogues = new Dictionary<string, EpgCatalogue>(StringComparer.Ordinal);
        var fetchedMissingCache = false;
        foreach (var source in sources)
        {
            var cacheFile = Path.Combine(epgCacheDir, $"{source.EpgSourceId}.xml");
            if (File.Exists(cacheFile))
            {
                var cachedXml = await File.ReadAllTextAsync(cacheFile, cancellationToken);
                catalogues[source.EpgSourceId] = string.IsNullOrWhiteSpace(cachedXml)
                    ? EpgCatalogue.Empty(source.EpgSourceId)
                    : xmltvParser.Parse(source.EpgSourceId, cachedXml);
                continue;
            }

            logger.LogInformation(
                "EPG source {EpgSourceId} ({Name}) has no cached payload; fetching it for build-only compilation.",
                source.EpgSourceId, source.Name);
            var startedUtc = timeProvider.GetUtcNow().UtcDateTime;
            var (result, xml) = await epgSourceFetcher.FetchAsync(source, provider, cacheFile, cancellationToken);
            var catalogue = string.IsNullOrWhiteSpace(xml)
                ? EpgCatalogue.Empty(source.EpgSourceId)
                : xmltvParser.Parse(source.EpgSourceId, xml);
            catalogues[source.EpgSourceId] = catalogue;

            await epgOutcomeRecorder.RecordAsync(source, result, catalogue, startedUtc, cancellationToken);
            await epgOutcomeRecorder.StageSourceChannelsAsync(source.EpgSourceId, catalogue.Channels, cancellationToken);
            fetchedMissingCache = true;
        }

        if (fetchedMissingCache)
            await db.SaveChangesAsync(cancellationToken);

        return new EpgData(sources, catalogues, null);
    }

    private async Task<List<EpgSource>> GetEnabledEpgSourcesAsync(
        Provider provider,
        CancellationToken cancellationToken)
    {
        var sources = await db.EpgSources
            .AsNoTracking()
            .Where(x => x.ProviderId == provider.ProviderId && x.Enabled)
            .OrderBy(x => x.Priority)
            .ToListAsync(cancellationToken);

        return sources.Count == 0
            ? await BackfillEpgSourceAsync(provider, cancellationToken)
            : sources;
    }

    private async Task<string> CompileEpgAsync(
        Provider provider,
        string profileId,
        EpgData data,
        IReadOnlyList<HeldChannel> held,
        IReadOnlySet<string> lineupChannelIds,
        bool keepOnlyOwnChannels,
        Stopwatch sw,
        CancellationToken cancellationToken)
    {
        var (sources, catalogues, recordRefreshMetrics) = data;
        if (sources.Count == 0)
            return EmptyXmltvDocument;

        // Run auto-mapping (non-blocking on failure). This also maps channels selected after
        // the last fetch so a build-only publish can include their cached guide data.
        try
        {
            await epgChannelMapper.AutoMapAsync(profileId, provider.ProviderId, [.. catalogues.Values], cancellationToken, lineupChannelIds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "EPG auto-mapping failed — continuing without updated mappings.");
        }

        // Load mappings for compile
        var mappings = await db.EpgChannelMappings
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId)
            .ToListAsync(cancellationToken);

        var mappingLookup = mappings.ToLookup(m => m.ProviderChannelId, StringComparer.Ordinal);

        // Build output channel list aligned to the same select-mode stream URL rules used
        // by BuildChannelIndex for live channel publishing.
        var liveChannels = await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.ProviderId == provider.ProviderId && x.Active && x.ContentType == "live")
            .ToListAsync(cancellationToken);

        var includedFilters = await db.ProfileGroupFilters
            .AsNoTracking()
            .Include(x => x.ProviderGroup)
            .Where(x => x.ProfileId == profileId
                        && x.ProviderGroup.ProviderId == provider.ProviderId
                        && (x.ProviderGroup.ContentType == "live" || x.ProviderGroup.ContentType == "mixed"))
            .ToListAsync(cancellationToken);

        var includedFilterLookup = includedFilters
            .Where(f => LineupReviewSemantics.IsGroupIncluded(f.Decision))
            .ToDictionary(
                f => f.ProviderGroup.RawName,
                f => new GroupFilterConfig(
                    f.ProfileGroupFilterId,
                    f.OutputName ?? f.ProviderGroup.RawName,
                    f.AutoNumStart,
                    f.AutoNumEnd,
                    f.SortOverride,
                    LineupReviewSemantics.NormalizeGroupMode(f.ChannelMode),
                    LineupReviewSemantics.NormalizeTrackingPolicy(f.TrackingPolicy),
                    f.TrackingKeywords),
                StringComparer.Ordinal);

        var filterSelectionsByFilterId = new Dictionary<string, Dictionary<string, ChannelOverride>>(StringComparer.Ordinal);
        if (includedFilterLookup.Count > 0)
        {
            var includedFilterIds = includedFilterLookup.Values.Select(f => f.ProfileGroupFilterId).ToList();

            var selections = await db.ProfileGroupChannelFilters
                .AsNoTracking()
                .Include(x => x.ProviderChannel)
                .Where(x => includedFilterIds.Contains(x.ProfileGroupFilterId))
                .ToListAsync(cancellationToken);

            filterSelectionsByFilterId = selections
                .GroupBy(x => x.ProfileGroupFilterId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g
                        .Where(x => !string.IsNullOrWhiteSpace(x.ProviderChannel.StreamUrl))
                        .GroupBy(x => x.ProviderChannel.StreamUrl!, StringComparer.Ordinal)
                        .ToDictionary(
                            sg => sg.Key,
                            sg => sg.Select(x => new ChannelOverride(
                                LineupReviewSemantics.NormalizeChannelState(x.State),
                                x.DisplayNameOverride,
                                x.OutputGroupName,
                                x.ChannelNumber,
                                x.TvgIdOverride)).First(),
                            StringComparer.Ordinal),
                    StringComparer.Ordinal);
        }

        var dbChannels = liveChannels
            .Where(ch =>
            {
                if (string.IsNullOrWhiteSpace(ch.StreamUrl) || string.IsNullOrWhiteSpace(ch.GroupTitle))
                    return false;

                if (!includedFilterLookup.TryGetValue(ch.GroupTitle!, out var filter))
                    return false;

                filterSelectionsByFilterId.TryGetValue(filter.ProfileGroupFilterId, out var streamStates);
                ChannelOverride? ov = null;
                var hasOverride = streamStates is not null
                                  && streamStates.TryGetValue(ch.StreamUrl!, out ov);

                var buildData = new ChannelBuildData(
                    ch.ProviderChannelId,
                    ch.ProviderChannelKey,
                    ch.DisplayName,
                    ch.StreamUrl,
                    ch.ContentType,
                    ch.GroupTitle,
                    ch.TvgId,
                    ch.TvgName,
                    ch.LogoUrl,
                    ch.IsEvent,
                    ch.IsPlaceholder,
                    ch.EventContentKey,
                    ch.EventTitle,
                    ch.EventSport,
                    ch.EventLeague,
                    ch.EventParticipantsJson);

                return ShouldIncludeLiveChannel(buildData, filter, hasOverride, ov);
            })
            .ToList();

        var prevChannelNumbers = await LoadPreviousChannelNumbersAsync(profileId, cancellationToken);

        var outputChannels = dbChannels
            .Where(ch => !string.IsNullOrWhiteSpace(ch.TvgId))
            .Select(ch => new OutputChannel(
                ch.ProviderChannelId,
                ch.TvgId!,
                ch.DisplayName,
                ch.LogoUrl,
                prevChannelNumbers.TryGetValue(ch.ProviderChannelId, out var n) ? n : null))
            .ToList();

        // A held channel takes its backup's programmes under the guide ID clients already know.
        var ownIds = outputChannels.Select(x => x.TvgId).ToHashSet(StringComparer.Ordinal);
        outputChannels.AddRange(held
            .Where(x => !string.IsNullOrWhiteSpace(x.Entry.TvgId) && ownIds.Add(x.Entry.TvgId))
            .Select(x => new OutputChannel(
                x.SourceProviderChannelId, x.Entry.TvgId!, x.Entry.DisplayName, x.Entry.LogoUrl, x.Entry.TvgChno)));

        // Compile
        var (compiledXml, report) = epgCompiler.Compile(outputChannels, sources, catalogues, mappingLookup);
        if (recordRefreshMetrics.HasValue)
        {
            metrics?.RecordEpgRefresh(
                success: recordRefreshMetrics.Value,
                channels: report.TotalChannels,
                programs: report.TotalProgrammes,
                unmatchedChannels: Math.Max(0, report.TotalChannels - report.MappedChannels));
        }

        // "Don't regress" guard: if compiled guide is empty and we have a previous active snapshot,
        // re-use the previous guide rather than publishing an empty one.
        if (report.TotalProgrammes == 0 && outputChannels.Count > 0)
        {
            logger.LogWarning("EPG compile produced 0 programmes — checking for previous guide to carry forward.");
            var prevXmltvPath = await GetPreviousActiveXmltvPathAsync(profileId, cancellationToken);
            if (prevXmltvPath is not null && File.Exists(prevXmltvPath))
            {
                var prevXml = await File.ReadAllTextAsync(prevXmltvPath, cancellationToken);
                if (!string.IsNullOrWhiteSpace(prevXml) && prevXml.Contains("<programme"))
                {
                    logger.LogWarning("Carrying forward previous snapshot guide to avoid EPG regression.");
                    // The previous guide may hold other providers' channels too.
                    return keepOnlyOwnChannels
                        ? XmltvMerger.Filter(prevXml, outputChannels.Select(x => x.TvgId!).ToHashSet(StringComparer.Ordinal))
                        : prevXml;
                }
            }
        }

        logger.LogInformation("EPG compiled in {Elapsed}ms.", sw.ElapsedMilliseconds);
        return compiledXml;
    }

    private async Task<List<EpgSource>> BackfillEpgSourceAsync(
        Provider provider,
        CancellationToken cancellationToken)
    {
        // Create a default EpgSource from provider configuration
        var hasProviderXmltv = !string.IsNullOrWhiteSpace(provider.XmltvUrl) ||
                               (provider.XtreamBaseUrl is not null && provider.XtreamIncludeXmltv);

        if (!hasProviderXmltv)
            return [];

        var now = DateTime.UtcNow;
        var isXtream = provider.XtreamBaseUrl is not null;

        var source = new EpgSource
        {
            EpgSourceId = Guid.NewGuid().ToString(),
            ProviderId = provider.ProviderId,
            Name = "Provider XMLTV",
            Kind = isXtream ? "provider_xmltv" : "xmltv_url",
            UrlOrPath = isXtream ? null : provider.XmltvUrl,
            Priority = 1,
            Enabled = true,
            TimeoutSeconds = provider.TimeoutSeconds,
            HeadersJson = isXtream ? null : provider.HeadersJson,
            UserAgent = isXtream ? null : provider.UserAgent,
            CreatedUtc = now,
            UpdatedUtc = now,
        };

        db.EpgSources.Add(source);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation("Auto-created EpgSource {EpgSourceId} for provider {ProviderId}.",
            source.EpgSourceId, provider.ProviderId);

        return [source];
    }

    private async Task<string?> GetPreviousActiveXmltvPathAsync(string profileId, CancellationToken cancellationToken)
    {
        var snap = await db.Snapshots
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Status == "active")
            .OrderByDescending(x => x.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        return snap?.XmltvPath;
    }

    private async Task<Dictionary<string, int>> LoadPreviousChannelNumbersAsync(
        string profileId, CancellationToken cancellationToken)
    {
        var snap = await db.Snapshots
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Status == "active")
            .OrderByDescending(x => x.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (snap is null || !File.Exists(snap.ChannelIndexPath))
            return [];

        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        await foreach (var entry in ChannelIndexStore.StreamAllAsync(snap.ChannelIndexPath, cancellationToken))
        {
            if (entry.TvgChno.HasValue && !string.IsNullOrEmpty(entry.ProviderChannelId))
                result[entry.ProviderChannelId] = entry.TvgChno.Value;
        }
        return result;
    }

    private async Task<Dictionary<ProviderGroupKey, string>> SyncProviderGroupsAsync(
        string providerId,
        IReadOnlyList<ParsedProviderChannel> channels,
        IReadOnlyList<ParsedCatalogItem>? catalogItems,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // Include ALL channels (live, vod, series) — determine dominant content type per group
        var groupData = channels
            .Where(x => !string.IsNullOrWhiteSpace(x.StreamUrl))
            .Select(x => (x.GroupTitle, ContentType: LiveClassifier.ClassifyContent(x.StreamUrl)))
            .Select(x => (GroupTitle: CatalogGroupTitle(x.GroupTitle, x.ContentType), x.ContentType))
            .Where(x => !string.IsNullOrWhiteSpace(x.GroupTitle))
            // Group identity is (name, content type). Providers routinely publish the same
            // category name as separate live, VOD and series categories; keeping them as one
            // row would let a live group's filter decision silently govern catalog content of
            // the same name, and would hide catalog items behind a live-labelled row.
            .GroupBy(x => new ProviderGroupKey(x.GroupTitle!, x.ContentType))
            .ToDictionary(g => g.Key, g => g.Count());

        if (catalogItems is not null)
        {
            foreach (var group in catalogItems
                         .Select(x => (GroupTitle: CatalogGroupTitle(x.GroupTitle, x.ContentType), x.ContentType))
                         .Where(x => !string.IsNullOrWhiteSpace(x.GroupTitle))
                         .GroupBy(x => new ProviderGroupKey(x.GroupTitle!, x.ContentType)))
            {
                // Catalog counts are titles. Series episode expansion is deliberately not
                // allowed to decide whether a category exists or how large it appears.
                groupData[group.Key] = group.Count();
            }
        }

        var existingGroups = await db.ProviderGroups
            .Include(x => x.ProfileGroupFilters)
            .Where(x => x.ProviderId == providerId)
            .ToListAsync(cancellationToken);

        var byKey = existingGroups.ToDictionary(x => new ProviderGroupKey(x.RawName, x.ContentType));
        var legacyMixedByName = existingGroups
            .Where(x => x.ContentType == "mixed")
            .ToDictionary(x => x.RawName, StringComparer.Ordinal);

        foreach (var (key, count) in groupData)
        {
            if (byKey.TryGetValue(key, out var existing))
            {
                existing.LastSeenUtc = now;
                existing.Active = true;
                existing.ChannelCount = count;
                continue;
            }

            // Reuse a legacy mixed row for its live successor. Keeping the row ID preserves
            // group decisions, channel selections, event rules and custom-group links across
            // an in-place upgrade instead of leaving a stale filter beside a new live filter.
            if (key.ContentType == "live" && legacyMixedByName.TryGetValue(key.RawName, out var legacyMixed))
            {
                legacyMixed.ContentType = "live";
                legacyMixed.LastSeenUtc = now;
                legacyMixed.Active = true;
                legacyMixed.ChannelCount = count;
                byKey[key] = legacyMixed;
                continue;
            }

            db.ProviderGroups.Add(new ProviderGroup
            {
                ProviderGroupId = Guid.NewGuid().ToString(),
                ProviderId = providerId,
                RawName = key.RawName,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Active = true,
                ChannelCount = count,
                ContentType = key.ContentType,
            });
        }

        foreach (var group in existingGroups)
        {
            // Legacy rows carrying the retired 'mixed' content type match no current key and
            // deactivate here; the next build recreates them as separate per-type rows.
            if (!groupData.ContainsKey(new ProviderGroupKey(group.RawName, group.ContentType)))
            {
                group.Active = false;
                group.ChannelCount = 0;
            }
        }

        // Categories the provider has permanently dropped (e.g. a genre it no longer serves)
        // are removed rather than left as 0-channel "missing" rows forever — but only when nobody
        // is using them. A group with user intent (a reviewed include decision, naming/numbering,
        // tracking, a custom-group link) or channel rows still pointing at it stays, so the user's
        // mapping survives a provider outage or rename. See the IsEmptyStale + TrackNewChannels
        // prompt surfaced in the group review UI for how the user is told about missing groups.
        var staleCandidates = existingGroups
            .Where(g => LineupReviewSemantics.IsEmptyStale(g.Active, g.ChannelCount, g.LastSeenUtc, now)
                        && !g.ProfileGroupFilters.Any(HasGroupUserIntent))
            .ToList();

        if (staleCandidates.Count > 0)
        {
            var linkedGroupIds = (await db.ProfileCustomGroupProviderLinks
                .AsNoTracking()
                .Where(l => l.ProviderGroup.ProviderId == providerId)
                .Select(l => l.ProviderGroupId)
                .Union(db.SharedGroupProviderLinks
                    .Where(l => l.ProviderGroup.ProviderId == providerId)
                    .Select(l => l.ProviderGroupId))
                .Union(db.ProfileCatalogGroupFilters
                    .Where(l => l.ProviderGroup.ProviderId == providerId)
                    .Select(l => l.ProviderGroupId))
                .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

            var groupIdsWithChannels = (await db.ProviderChannels
                .AsNoTracking()
                .Where(c => c.ProviderId == providerId && c.ProviderGroupId != null)
                .Select(c => c.ProviderGroupId!)
                .Distinct()
                .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

            var staleGroups = staleCandidates
                .Where(g => !linkedGroupIds.Contains(g.ProviderGroupId)
                            && !groupIdsWithChannels.Contains(g.ProviderGroupId))
                .ToList();

            if (staleGroups.Count > 0)
                db.ProviderGroups.RemoveRange(staleGroups);
        }

        await db.SaveChangesAsync(cancellationToken);

        return await db.ProviderGroups
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId)
            .ToDictionaryAsync(x => new ProviderGroupKey(x.RawName, x.ContentType), x => x.ProviderGroupId, cancellationToken);
    }

    /// <summary>
    /// True when a profile's filter row for a provider group carries a decision or setting the user
    /// made. Such a group must never be removed by stale-group cleanup. A filter that is merely
    /// "new" (never reviewed) or an excluded group with no settings is not user intent.
    /// </summary>
    internal static bool HasGroupUserIntent(ProfileGroupFilter filter)
        => filter.TrackNewChannels
           || (LineupReviewSemantics.IsGroupIncluded(filter.Decision) && !filter.IsNew)
           || !string.IsNullOrWhiteSpace(filter.OutputName)
           || filter.AutoNumStart is not null
           || filter.AutoNumEnd is not null
           || filter.SortOverride is not null
           || !string.IsNullOrWhiteSpace(filter.TrackingKeywords)
           || !string.Equals(
               LineupReviewSemantics.NormalizeTrackingPolicy(filter.TrackingPolicy),
               LineupReviewSemantics.TrackingPolicyReview,
               StringComparison.Ordinal);

    /// <summary>
    /// Identity of a provider group: the raw category name plus the kind of content it carries.
    /// Ordinal, case-sensitive — provider category names are treated as opaque.
    /// </summary>
    internal readonly record struct ProviderGroupKey(string RawName, string ContentType);

    /// <summary>
    /// Movies and series without a category are stored and published under a fixed one, so a build
    /// from the stored catalog keeps them. A live channel without a group stays without one.
    /// </summary>
    internal static string? CatalogGroupTitle(string? groupTitle, string contentType)
        => !string.IsNullOrWhiteSpace(groupTitle) ? groupTitle
            : contentType == "series" ? "Series"
            : contentType == "vod" ? "Movies"
            : groupTitle;

    private async Task SyncCatalogItemsAsync(
        Provider provider,
        IReadOnlyList<ParsedProviderChannel> channels,
        IReadOnlyList<ParsedCatalogItem>? catalogItems,
        IReadOnlyDictionary<ProviderGroupKey, string> groupNameToId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var applicableTypes = new HashSet<string>(StringComparer.Ordinal);
        if (provider.IncludeVod)
            applicableTypes.Add("vod");
        if (provider.IncludeSeries)
            applicableTypes.Add("series");

        var rows = new Dictionary<(string ProviderGroupId, string ProviderItemKey, string ContentType),
            (string Title, int EpisodeCount, string? ArtworkUrl, string? StreamUrl)>();

        // Per-episode StreamUrl for M3U-sourced series only (channel.CatalogItemId empty — no
        // Xtream series id). Xtream series episodes are already durable via XtreamSeriesCache
        // (get_series_info), so they don't need a row here.
        var seriesEpisodeRows = new Dictionary<(string ProviderGroupId, string ProviderItemKey, string EpisodeKey),
            (string Title, string StreamUrl)>();
        for (var index = 0; index < channels.Count; index++)
        {
            if ((index & 0x3FFF) == 0)
                cancellationToken.ThrowIfCancellationRequested();

            var channel = channels[index];
            if (string.IsNullOrWhiteSpace(channel.StreamUrl))
                continue;

            var contentType = LiveClassifier.ClassifyContent(channel.StreamUrl);
            if (contentType is not ("vod" or "series"))
                continue;

            applicableTypes.Add(contentType);
            if (!groupNameToId.TryGetValue(
                    new ProviderGroupKey(CatalogGroupTitle(channel.GroupTitle, contentType)!, contentType),
                    out var providerGroupId))
                continue;

            // Kept exactly as the provider sent it: stream keys are made from it, so a trimmed copy
            // would give a build other URLs than the refresh before it.
            var title = channel.CatalogTitle;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = contentType == "series"
                    ? ExtractSeriesName(channel.DisplayName)
                    : channel.DisplayName;
            }
            if (string.IsNullOrWhiteSpace(title))
                continue;

            var providerItemKey = !string.IsNullOrWhiteSpace(channel.CatalogItemId)
                ? $"id:{channel.CatalogItemId.Trim()}"
                : $"derived:{HashCatalogIdentity(contentType == "series" ? title : channel.StreamUrl)}";
            var key = (providerGroupId, providerItemKey, contentType);
            if (rows.TryGetValue(key, out var existing))
            {
                if (contentType == "series")
                    rows[key] = (existing.Title, existing.EpisodeCount + 1, existing.ArtworkUrl ?? channel.LogoUrl, existing.StreamUrl);
            }
            else
            {
                // Series rows aggregate many episodes under one catalog entry, so a single
                // StreamUrl wouldn't mean anything there — VOD is one file per row, so its
                // StreamUrl is stored directly and lets build-only rebuild the channel without a
                // live fetch.
                rows.Add(key, (title, contentType == "series" ? 1 : 0, channel.LogoUrl,
                    contentType == "vod" ? channel.StreamUrl : null));
            }

            // M3U series: this line IS the episode, with its own real StreamUrl — persist it
            // per-episode (keyed by the same providerGroupId/providerItemKey as the aggregate
            // row above) so build-only can rebuild it later without a live fetch, the way
            // XtreamSeriesCache already does for Xtream series.
            if (contentType == "series" && string.IsNullOrWhiteSpace(channel.CatalogItemId))
            {
                var episodeTitle = channel.DisplayName.Trim();
                if (!string.IsNullOrWhiteSpace(episodeTitle))
                {
                    var episodeKey = HashCatalogIdentity(channel.StreamUrl);
                    seriesEpisodeRows[(providerGroupId, providerItemKey, episodeKey)] = (episodeTitle, channel.StreamUrl);
                }
            }
        }

        if (catalogItems is not null)
        {
            foreach (var item in catalogItems)
            {
                if (string.IsNullOrWhiteSpace(item.ProviderItemId)
                    || string.IsNullOrWhiteSpace(item.Title)
                    || item.ContentType is not ("vod" or "series")
                    || !groupNameToId.TryGetValue(new ProviderGroupKey(CatalogGroupTitle(item.GroupTitle, item.ContentType)!, item.ContentType), out var providerGroupId))
                    continue;

                applicableTypes.Add(item.ContentType);
                var key = (providerGroupId, $"id:{item.ProviderItemId.Trim()}", item.ContentType);
                if (rows.TryGetValue(key, out var expanded))
                    rows[key] = (item.Title, expanded.EpisodeCount, item.ArtworkUrl ?? expanded.ArtworkUrl, expanded.StreamUrl);
                else
                    rows[key] = (item.Title, 0, item.ArtworkUrl, null);
            }
        }

        if (applicableTypes.Count == 0)
            return;

        var connection = (SqliteConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(cancellationToken);

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.Transaction = (SqliteTransaction)transaction;
            deactivate.CommandText = applicableTypes.Count == 2
                ? "UPDATE catalog_items SET active = 0 WHERE provider_id = $providerId AND content_type IN ('vod', 'series')"
                : "UPDATE catalog_items SET active = 0 WHERE provider_id = $providerId AND content_type = $contentType";
            deactivate.Parameters.AddWithValue("$providerId", provider.ProviderId);
            if (applicableTypes.Count == 1)
                deactivate.Parameters.AddWithValue("$contentType", applicableTypes.Single());
            await deactivate.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var upsert = connection.CreateCommand();
        upsert.Transaction = (SqliteTransaction)transaction;
        upsert.CommandText =
            """
            INSERT INTO catalog_items (
                catalog_item_id, provider_id, provider_group_id, provider_item_key,
                content_type, title, artwork_url, stream_url, episode_count, first_seen_utc, last_seen_utc, active)
            VALUES (
                $catalogItemId, $providerId, $providerGroupId, $providerItemKey,
                $contentType, $title, $artworkUrl, $streamUrl, $episodeCount, $now, $now, 1)
            ON CONFLICT(provider_group_id, provider_item_key) DO UPDATE SET
                content_type = excluded.content_type,
                title = excluded.title,
                artwork_url = excluded.artwork_url,
                stream_url = excluded.stream_url,
                episode_count = excluded.episode_count,
                last_seen_utc = excluded.last_seen_utc,
                active = 1
            """;
        upsert.Parameters.Add("$catalogItemId", SqliteType.Text);
        upsert.Parameters.Add("$providerId", SqliteType.Text);
        upsert.Parameters.Add("$providerGroupId", SqliteType.Text);
        upsert.Parameters.Add("$providerItemKey", SqliteType.Text);
        upsert.Parameters.Add("$contentType", SqliteType.Text);
        upsert.Parameters.Add("$title", SqliteType.Text);
        upsert.Parameters.Add("$artworkUrl", SqliteType.Text);
        upsert.Parameters.Add("$streamUrl", SqliteType.Text);
        upsert.Parameters.Add("$episodeCount", SqliteType.Integer);
        upsert.Parameters.Add("$now", SqliteType.Text);

        var nowText = now.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var (key, value) in rows)
        {
            upsert.Parameters["$catalogItemId"].Value = Guid.NewGuid().ToString();
            upsert.Parameters["$providerId"].Value = provider.ProviderId;
            upsert.Parameters["$providerGroupId"].Value = key.ProviderGroupId;
            upsert.Parameters["$providerItemKey"].Value = key.ProviderItemKey;
            upsert.Parameters["$contentType"].Value = key.ContentType;
            upsert.Parameters["$title"].Value = value.Title;
            upsert.Parameters["$artworkUrl"].Value = (object?)value.ArtworkUrl ?? DBNull.Value;
            upsert.Parameters["$streamUrl"].Value = (object?)value.StreamUrl ?? DBNull.Value;
            upsert.Parameters["$episodeCount"].Value = value.EpisodeCount;
            upsert.Parameters["$now"].Value = nowText;
            await upsert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (applicableTypes.Contains("series"))
        {
            await using (var deactivateEpisodes = connection.CreateCommand())
            {
                deactivateEpisodes.Transaction = (SqliteTransaction)transaction;
                deactivateEpisodes.CommandText = "UPDATE catalog_series_episodes SET active = 0 WHERE provider_id = $providerId";
                deactivateEpisodes.Parameters.AddWithValue("$providerId", provider.ProviderId);
                await deactivateEpisodes.ExecuteNonQueryAsync(cancellationToken);
            }

            if (seriesEpisodeRows.Count > 0)
            {
                await using var upsertEpisode = connection.CreateCommand();
                upsertEpisode.Transaction = (SqliteTransaction)transaction;
                upsertEpisode.CommandText =
                    """
                    INSERT INTO catalog_series_episodes (
                        catalog_series_episode_id, provider_id, provider_group_id, provider_item_key,
                        episode_key, title, stream_url, first_seen_utc, last_seen_utc, active)
                    VALUES (
                        $catalogSeriesEpisodeId, $providerId, $providerGroupId, $providerItemKey,
                        $episodeKey, $title, $streamUrl, $now, $now, 1)
                    ON CONFLICT(provider_group_id, provider_item_key, episode_key) DO UPDATE SET
                        title = excluded.title,
                        stream_url = excluded.stream_url,
                        last_seen_utc = excluded.last_seen_utc,
                        active = 1
                    """;
                upsertEpisode.Parameters.Add("$catalogSeriesEpisodeId", SqliteType.Text);
                upsertEpisode.Parameters.Add("$providerId", SqliteType.Text);
                upsertEpisode.Parameters.Add("$providerGroupId", SqliteType.Text);
                upsertEpisode.Parameters.Add("$providerItemKey", SqliteType.Text);
                upsertEpisode.Parameters.Add("$episodeKey", SqliteType.Text);
                upsertEpisode.Parameters.Add("$title", SqliteType.Text);
                upsertEpisode.Parameters.Add("$streamUrl", SqliteType.Text);
                upsertEpisode.Parameters.Add("$now", SqliteType.Text);

                foreach (var (key, value) in seriesEpisodeRows)
                {
                    upsertEpisode.Parameters["$catalogSeriesEpisodeId"].Value = Guid.NewGuid().ToString();
                    upsertEpisode.Parameters["$providerId"].Value = provider.ProviderId;
                    upsertEpisode.Parameters["$providerGroupId"].Value = key.ProviderGroupId;
                    upsertEpisode.Parameters["$providerItemKey"].Value = key.ProviderItemKey;
                    upsertEpisode.Parameters["$episodeKey"].Value = key.EpisodeKey;
                    upsertEpisode.Parameters["$title"].Value = value.Title;
                    upsertEpisode.Parameters["$streamUrl"].Value = value.StreamUrl;
                    upsertEpisode.Parameters["$now"].Value = nowText;
                    await upsertEpisode.ExecuteNonQueryAsync(cancellationToken);
                }
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static string HashCatalogIdentity(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>Returns the number of group choices created.</summary>
    private async Task<int> SyncGroupFiltersAsync(
        string profileId,
        string providerId,
        bool markNewGroups,
        CancellationToken cancellationToken)
    {
        // Only live groups are mappable — VOD/series bypass group mapping entirely and are
        // controlled by the provider's IncludeVod/IncludeSeries flags.
        var allGroupIds = await db.ProviderGroups
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId && x.ContentType == "live")
            .Select(x => x.ProviderGroupId)
            .ToListAsync(cancellationToken);

        var existingFilterGroupIds = await db.ProfileGroupFilters
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId)
            .Select(x => x.ProviderGroupId)
            .ToHashSetAsync(cancellationToken);

        var now = DateTime.UtcNow;
        var newFilters = allGroupIds
            .Where(id => !existingFilterGroupIds.Contains(id))
            .Select(id => new ProfileGroupFilter
            {
                ProfileGroupFilterId = Guid.NewGuid().ToString(),
                ProfileId = profileId,
                ProviderGroupId = id,
                Decision = LineupReviewSemantics.GroupDecisionInclude,
                IsNew = markNewGroups,
                ChannelMode = LineupReviewSemantics.GroupModeManualReview,
                TrackingPolicy = LineupReviewSemantics.TrackingPolicyReview,
                TrackNewChannels = false,
                CreatedUtc = now,
                UpdatedUtc = now,
            })
            .ToList();

        if (newFilters.Count > 0)
        {
            db.ProfileGroupFilters.AddRange(newFilters);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Created {Count} new group filter(s) (auto-included) for profile {ProfileId}.", newFilters.Count, profileId);
        }

        return newFilters.Count;
    }

    private async Task SyncPendingChannelReviewsAsync(
        string profileId,
        string providerId,
        DateTime now,
        bool queueNewRowsForReview,
        CancellationToken cancellationToken)
    {
        var manualReviewFilters = await db.ProfileGroupFilters
            .AsNoTracking()
            .Include(x => x.ProviderGroup)
            .Where(x => x.ProfileId == profileId
                        && x.ProviderGroup.ProviderId == providerId
                        && x.ProviderGroup.ContentType == "live")
            .ToListAsync(cancellationToken);

        var candidateFilters = manualReviewFilters
            .Where(f =>
                LineupReviewSemantics.IsGroupIncluded(f.Decision)
                && LineupReviewSemantics.NormalizeGroupMode(f.ChannelMode) == LineupReviewSemantics.GroupModeManualReview
                && LineupReviewSemantics.ShouldQueuePending(f.TrackingPolicy)
                && f.TrackNewChannels)
            .ToList();

        if (candidateFilters.Count == 0)
            return;

        var filterByProviderGroupId = candidateFilters
            .ToDictionary(f => f.ProviderGroupId, StringComparer.Ordinal);

        var providerGroupIds = filterByProviderGroupId.Keys.ToList();

        var activeChannels = await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId
                        && x.Active
                        && x.ContentType == "live"
                        && !x.IsPlaceholder
                        && x.ProviderGroupId != null
                        && providerGroupIds.Contains(x.ProviderGroupId!))
            .Select(x => new
            {
                x.ProviderChannelId,
                ProviderGroupId = x.ProviderGroupId!,
            })
            .ToListAsync(cancellationToken);

        if (activeChannels.Count == 0)
            return;

        var filterIds = candidateFilters.Select(x => x.ProfileGroupFilterId).ToList();
        var activeChannelIds = activeChannels.Select(x => x.ProviderChannelId).ToList();

        var existing = await db.ProfileGroupChannelFilters
            .AsNoTracking()
            .Where(x => filterIds.Contains(x.ProfileGroupFilterId)
                        && activeChannelIds.Contains(x.ProviderChannelId))
            .Select(x => new { x.ProfileGroupFilterId, x.ProviderChannelId })
            .ToListAsync(cancellationToken);

        var existingSet = existing
            .Select(x => $"{x.ProfileGroupFilterId}:{x.ProviderChannelId}")
            .ToHashSet(StringComparer.Ordinal);

        var newRowState = queueNewRowsForReview
            ? LineupReviewSemantics.ChannelStatePending
            : LineupReviewSemantics.ChannelStateExcluded;

        var newRows = new List<ProfileGroupChannelFilter>();
        foreach (var channel in activeChannels)
        {
            if (!filterByProviderGroupId.TryGetValue(channel.ProviderGroupId, out var filter))
                continue;

            var key = $"{filter.ProfileGroupFilterId}:{channel.ProviderChannelId}";
            if (existingSet.Contains(key))
                continue;

            newRows.Add(new ProfileGroupChannelFilter
            {
                ProfileGroupChannelFilterId = Guid.NewGuid().ToString(),
                ProfileGroupFilterId = filter.ProfileGroupFilterId,
                ProviderChannelId = channel.ProviderChannelId,
                State = newRowState,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        if (newRows.Count == 0)
            return;

        db.ProfileGroupChannelFilters.AddRange(newRows);
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Created {Count} {State} channel review row(s) for profile {ProfileId}, provider {ProviderId}.",
            newRows.Count,
            newRowState,
            profileId,
            providerId);
    }

    // Below this many active channels a percentage means little (4 -> 1 is noise), so only an empty
    // fetch is treated as suspect.
    internal const int SuspectRatioMinPreviousChannels = 10;

    /// <summary>
    /// True when a fetch looks like a failure rather than a real lineup change: it returned nothing, or
    /// (for a lineup big enough for ratios to mean something) kept less than <paramref name="minRetainedRatio"/>
    /// of the channels currently active. Compared against what we already have, so 30 -> 20 is a normal
    /// change while 10,000 -> 30 is not. Growth is never suspect — it only adds rows.
    /// </summary>
    internal static bool IsSuspectLineupDrop(int previousActive, int incoming, double minRetainedRatio)
    {
        if (previousActive <= 0)
            return false;

        if (incoming == 0)
            return true;

        return previousActive >= SuspectRatioMinPreviousChannels
               && incoming < previousActive * minRetainedRatio;
    }

    private static bool IsSimilarCount(int a, int b)
        => Math.Abs(a - b) <= Math.Max(a, b) * 0.05;

    /// <summary>
    /// Returns a summary when the fetch should be held (nothing written, last lineup kept), otherwise null.
    /// A held fetch is accepted after <see cref="SnapshotOptions.SuspectFetchAcceptAfterRuns"/> consecutive
    /// refreshes return the same reduced lineup, so a provider that genuinely shrinks is not stuck forever.
    /// </summary>
    private async Task<string?> HoldSuspectFetchAsync(
        Provider provider,
        string profileId,
        FetchRun fetchRun,
        PlaylistFetchResult playlist,
        CancellationToken cancellationToken)
    {
        var options = snapshotOptions.Value;

        // Channels in groups the user excluded are never synced, so they count on neither side.
        var unsyncedGroupIds = await GetUnsyncedGroupIdsAsync(provider.ProviderId, cancellationToken);
        var excludedGroups = (await db.ProviderGroups
            .AsNoTracking()
            .Where(x => unsyncedGroupIds.Contains(x.ProviderGroupId))
            .Select(x => x.RawName)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var activeByGroup = await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.ProviderId == provider.ProviderId && x.Active && x.ContentType == "live")
            .GroupBy(x => x.GroupTitle)
            .Select(g => new { Group = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var previousActive = activeByGroup
            .Where(g => g.Group is null || !excludedGroups.Contains(g.Group))
            .Sum(g => g.Count);

        var incoming = playlist.Channels.Count(ch =>
            !string.IsNullOrWhiteSpace(ch.DisplayName)
            && !string.IsNullOrWhiteSpace(ch.StreamUrl)
            && LiveClassifier.ClassifyContent(ch.StreamUrl) == "live"
            && (ch.GroupTitle is null || !excludedGroups.Contains(ch.GroupTitle)));

        if (!IsSuspectLineupDrop(previousActive, incoming, options.SuspectFetchMinRetainedRatio))
            return null;

        // Consecutive held runs so far. Network failures in between say nothing about the lineup.
        var recent = await db.FetchRuns
            .AsNoTracking()
            .Where(x => x.ProviderId == provider.ProviderId && x.FetchRunId != fetchRun.FetchRunId && x.Type == "snapshot")
            .OrderByDescending(x => x.StartedUtc)
            .Take(20)
            .Select(x => new { x.Status, x.ChannelCountSeen })
            .ToListAsync(cancellationToken);

        var priorHeldCounts = new List<int?>();
        foreach (var run in recent)
        {
            if (run.Status is "fail" or "running") continue;
            if (run.Status != "suspect") break;
            priorHeldCounts.Add(run.ChannelCountSeen);
        }

        var acceptAfter = options.SuspectFetchAcceptAfterRuns;
        var needed = acceptAfter - 1;
        var total = playlist.Channels.Count;
        var stable = acceptAfter > 0
                     && priorHeldCounts.Count >= needed
                     && priorHeldCounts.Take(needed).All(c => c is not null && IsSimilarCount(c.Value, total));

        if (stable)
        {
            logger.LogWarning(
                "Provider {ProviderId}: accepting a reduced lineup ({Incoming} live channel(s), was {Previous}) after {Runs} consecutive matching fetches.",
                provider.ProviderId, incoming, previousActive, acceptAfter);
            await PublishSystemEventBestEffortAsync(
                SystemEventSeverity.Warning,
                SystemEventTypes.ProviderFetchSuspect,
                $"Provider '{provider.Name}' lineup change accepted",
                $"The provider has consistently returned {incoming} live channels (was {previousActive}), so the new lineup was applied. Channels you mapped are kept even if the provider no longer lists them.",
                providerId: provider.ProviderId);
            return null;
        }

        var retry = acceptAfter > 0
            ? $" It will be applied automatically if the next {acceptAfter - 1 - priorHeldCounts.Count} refresh(es) return the same lineup."
            : string.Empty;
        var summary = incoming == 0
            ? $"The fetch returned no live channels but {previousActive} are currently active; the last known lineup was kept.{retry}"
            : $"The fetch returned {incoming} live channel(s) but {previousActive} are currently active; the last known lineup was kept.{retry}";

        fetchRun.FinishedUtc = DateTime.UtcNow;
        fetchRun.Status = "suspect";
        fetchRun.ErrorSummary = summary;
        fetchRun.ChannelCountSeen = total;
        fetchRun.PlaylistBytes = (int)Math.Min(playlist.Bytes, int.MaxValue);
        // Use CancellationToken.None — must persist even if the run was cancelled
        await db.SaveChangesAsync(CancellationToken.None);

        logger.LogWarning("Provider {ProviderId}: holding suspect fetch — {Summary}", provider.ProviderId, summary);

        // One event per streak, not one per refresh.
        if (priorHeldCounts.Count == 0)
        {
            await PublishSystemEventBestEffortAsync(
                SystemEventSeverity.Warning,
                SystemEventTypes.ProviderFetchSuspect,
                $"Provider '{provider.Name}' returned an incomplete lineup",
                summary,
                providerId: provider.ProviderId);
        }

        return summary;
    }

    private sealed class IncomingChannel(
        ParsedProviderChannel parsed,
        string contentType,
        string? groupId,
        EventChannelClassification eventClassification,
        string locator,
        string newKey,
        string legacyKey)
    {
        public ParsedProviderChannel Parsed { get; } = parsed;
        public string ContentType { get; } = contentType;
        public string? GroupId { get; } = groupId;
        public EventChannelClassification EventClassification { get; } = eventClassification;
        public string Locator { get; } = locator;
        public string NewKey { get; } = newKey;
        public string LegacyKey { get; } = legacyKey;
        public ProviderChannel? Match { get; set; }

        /// <summary>
        /// Set when the row was matched by its exact pre-v2 key. The published StreamKey that downstream
        /// clients (Jellyfin, NextPVR, HDHR) track is a hash that includes this key, so rewriting it would
        /// change every channel's identity on upgrade. Such rows keep their key until a URL or name change
        /// moves them to v2 (their StreamKey would have changed then anyway).
        /// </summary>
        public bool KeepExistingKey { get; set; }
    }

    private const int MassChangeMinChannels = 50;

    /// <summary>
    /// Live groups whose channels are not synced: excluded by every profile using the provider, and
    /// holding no channel that is assigned as a source.
    /// </summary>
    private async Task<HashSet<string>> GetUnsyncedGroupIdsAsync(string providerId, CancellationToken cancellationToken)
    {
        var profileIds = await db.ProfileProviders
            .Where(x => x.ProviderId == providerId && x.Enabled && x.Profile.Enabled)
            .Select(x => x.ProfileId)
            .ToListAsync(cancellationToken);

        var excluded = (await db.ProfileGroupFilters
            .AsNoTracking()
            .Where(x => profileIds.Contains(x.ProfileId)
                        && x.Decision == "exclude"
                        && x.ProviderGroup.ProviderId == providerId
                        && x.ProviderGroup.ContentType == "live")
            .Select(x => new { x.ProviderGroupId, x.ProfileId })
            .ToListAsync(cancellationToken))
            .GroupBy(x => x.ProviderGroupId)
            .Where(g => g.Select(x => x.ProfileId).Distinct().Count() == profileIds.Count)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (excluded.Count > 0)
        {
            var needed = await db.ChannelSources
                .Where(x => x.ProviderId == providerId && x.ProviderChannel.ProviderGroupId != null)
                .Select(x => x.ProviderChannel.ProviderGroupId!)
                .Union(db.SharedGroupChannels
                    .Where(x => x.ProviderChannel.ProviderId == providerId && x.ProviderChannel.ProviderGroupId != null)
                    .Select(x => x.ProviderChannel.ProviderGroupId!))
                .Union(db.SharedGroupChannelSources
                    .Where(x => x.ProviderChannel.ProviderId == providerId && x.ProviderChannel.ProviderGroupId != null)
                    .Select(x => x.ProviderChannel.ProviderGroupId!))
                .Union(db.SharedGroupProviderLinks
                    .Where(x => x.ProviderGroup.ProviderId == providerId)
                    .Select(x => x.ProviderGroupId))
                .ToListAsync(cancellationToken);
            excluded.ExceptWith(needed);
        }

        return excluded;
    }

    private async Task SyncProviderChannelsAsync(
        string profileId,
        string providerId,
        string fetchRunId,
        IReadOnlyList<ParsedProviderChannel> channels,
        IReadOnlyDictionary<ProviderGroupKey, string> groupNameToId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // Identity v2: the provider-native stream id (or the URL path with host, scheme and credentials
        // stripped) + tvg-id + group. Host, credentials and display name are deliberately NOT part of it,
        // so a provider URL change or a channel rename keeps the row — and every mapping attached to it.
        static string BuildStableIdentity(ParsedProviderChannel ch, string locator)
            => $"v2\u001f{ch.ProviderChannelKey}\u001f{locator}\u001f{ch.GroupTitle}";

        // Pre-v2 identity (raw stream URL + display name). Kept only to recognise rows written before
        // v2 existed so they are adopted in place instead of being orphaned by a mass rekey. Matched rows
        // keep their key (see IncomingChannel.KeepExistingKey) so published stream keys do not change.
        static string BuildLegacyIdentity(ParsedProviderChannel ch)
        {
            return !string.IsNullOrWhiteSpace(ch.ProviderChannelKey)
                ? $"{ch.ProviderChannelKey}\u001f{ch.StreamUrl}\u001f{ch.GroupTitle}\u001f{ch.DisplayName}"
                : $"{ch.DisplayName}\u001f{ch.StreamUrl}\u001f{ch.GroupTitle}";
        }

        static string DeriveChannelKey(string stableIdentity, int occurrence)
        {
            // Preserve exact duplicate lines from provider feeds by adding an occurrence suffix.
            // Most channels are occurrence=1 and keep a stable key derived from identity fields.
            var keyedIdentity = occurrence > 1 ? $"{stableIdentity}\u001fdup:{occurrence}" : stableIdentity;
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyedIdentity));
            return Convert.ToBase64String(hash).Replace('+', '-').Replace('/', '_').TrimEnd('=')[..16];
        }

        // Skip syncing channels for excluded groups — they get deactivated below via unseen-key sweep.
        var excludedGroupIds = await GetUnsyncedGroupIdsAsync(providerId, cancellationToken);

        // Purge any VOD/series rows from previous runs — only live channels are persisted.
        await db.ProviderChannels
            .Where(x => x.ProviderId == providerId && (x.ContentType == "vod" || x.ContentType == "series"))
            .ExecuteDeleteAsync(cancellationToken);

        var existingChannels = await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId)
            .ToListAsync(cancellationToken);

        var byKey = existingChannels
            .Where(x => x.ProviderChannelKey is not null)
            .ToDictionary(x => x.ProviderChannelKey!, StringComparer.Ordinal);

        // Pass 1 — filter the feed and compute each channel's identity.
        var incoming = new List<IncomingChannel>(channels.Count);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var occurrenceByStableIdentity = new Dictionary<string, int>(StringComparer.Ordinal);
        var occurrenceByLegacyIdentity = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var ch in channels)
        {
            if (string.IsNullOrWhiteSpace(ch.DisplayName) || string.IsNullOrWhiteSpace(ch.StreamUrl)) continue;

            // Only live channels are persisted — VOD/series are handled in-memory during snapshot build.
            var contentType = LiveClassifier.ClassifyContent(ch.StreamUrl);
            if (contentType != "live") continue;

            // Resolve against the live row for this name — a same-named catalog category is a
            // separate group and must never claim a live channel.
            var groupId = ch.GroupTitle is not null
                          && groupNameToId.TryGetValue(new ProviderGroupKey(ch.GroupTitle, contentType), out var gid)
                ? (string?)gid : null;

            // Lazy: skip channels from excluded groups entirely.
            if (groupId is not null && excludedGroupIds.Contains(groupId)) continue;

            var locator = ProviderChannelNormalizer.BuildStreamLocator(ch.StreamUrl, ch.ProviderStreamId);
            var stableIdentity = BuildStableIdentity(ch, locator);
            var occurrence = occurrenceByStableIdentity.GetValueOrDefault(stableIdentity) + 1;
            occurrenceByStableIdentity[stableIdentity] = occurrence;

            var key = DeriveChannelKey(stableIdentity, occurrence);
            if (!seenKeys.Add(key)) continue;

            var legacyIdentity = BuildLegacyIdentity(ch);
            var legacyOccurrence = occurrenceByLegacyIdentity.GetValueOrDefault(legacyIdentity) + 1;
            occurrenceByLegacyIdentity[legacyIdentity] = legacyOccurrence;

            incoming.Add(new IncomingChannel(
                ch,
                contentType,
                groupId,
                EventChannelClassifier.Classify(ch.DisplayName, ch.GroupTitle),
                locator,
                key,
                DeriveChannelKey(legacyIdentity, legacyOccurrence)));
        }

        // Pass 2 — match incoming channels to existing rows. A claimed row keeps its ProviderChannelId,
        // which is what every selection, custom-group membership, number and EPG mapping points at.
        var claimed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var inc in incoming)
        {
            if (byKey.TryGetValue(inc.NewKey, out var existing) && claimed.Add(existing.ProviderChannelId))
                inc.Match = existing;
        }

        var adoptedByLegacyKey = 0;
        foreach (var inc in incoming.Where(x => x.Match is null))
        {
            if (byKey.TryGetValue(inc.LegacyKey, out var existing) && claimed.Add(existing.ProviderChannelId))
            {
                inc.Match = existing;
                inc.KeepExistingKey = true;
                adoptedByLegacyKey++;
            }
        }

        // Fallback tiers for rows whose key no longer matches (provider renumbered or changed its
        // URL scheme). Only an unambiguous 1:1 match is adopted; anything ambiguous is left alone and
        // the old row is protected from deletion by the reference-aware retention purge.
        var adoptedByFallback = AdoptUnambiguousMatches(incoming, existingChannels, claimed, useLocator: true);
        adoptedByFallback += AdoptUnambiguousMatches(incoming, existingChannels, claimed, useLocator: false);

        // Captured before pass 3 mutates the tracked rows. Channels in groups the user excluded
        // deactivate by design, so they don't count toward the mass-change check.
        bool InScope(ProviderChannel c) => c.ProviderGroupId is null || !excludedGroupIds.Contains(c.ProviderGroupId);
        var previouslyActive = existingChannels.Count(c => c.Active && InScope(c));

        // Pass 3 — apply.
        var toUpdate = new List<ProviderChannel>();
        var newCount = 0;
        var updatedCount = 0;

        foreach (var inc in incoming)
        {
            var ch = inc.Parsed;
            var eventClassification = inc.EventClassification;

            if (inc.Match is { } entity)
            {
                if (!inc.KeepExistingKey)
                    entity.ProviderChannelKey = inc.NewKey;
                entity.DisplayName = ch.DisplayName;
                entity.TvgId = ch.TvgId;
                entity.TvgName = ch.TvgName;
                entity.LogoUrl = ch.LogoUrl;
                entity.StreamUrl = ch.StreamUrl;
                entity.GroupTitle = ch.GroupTitle;
                entity.ProviderGroupId = inc.GroupId;
                entity.ContentType = inc.ContentType;
                entity.IsEvent = eventClassification.IsEvent;
                entity.IsPlaceholder = eventClassification.IsPlaceholder;
                entity.EventSlotKey = eventClassification.EventSlotKey;
                entity.EventContentKey = eventClassification.EventContentKey;
                entity.EventTitle = eventClassification.EventTitle;
                entity.EventSport = eventClassification.EventSport;
                entity.EventLeague = eventClassification.EventLeague;
                entity.EventParticipantsJson = eventClassification.EventParticipantsJson;
                entity.EventStartUtc = null;
                entity.EventEndUtc = null;
                entity.LastSeenUtc = now;
                entity.Active = true;
                entity.LastFetchRunId = fetchRunId;
                toUpdate.Add(entity);
                updatedCount++;
            }
            else
            {
                db.ProviderChannels.Add(new ProviderChannel
                {
                    ProviderChannelId = Guid.NewGuid().ToString(),
                    ProviderId = providerId,
                    ProviderChannelKey = inc.NewKey,
                    DisplayName = ch.DisplayName,
                    TvgId = ch.TvgId,
                    TvgName = ch.TvgName,
                    LogoUrl = ch.LogoUrl,
                    StreamUrl = ch.StreamUrl,
                    GroupTitle = ch.GroupTitle,
                    ProviderGroupId = inc.GroupId,
                    ContentType = inc.ContentType,
                    IsEvent = eventClassification.IsEvent,
                    IsPlaceholder = eventClassification.IsPlaceholder,
                    EventSlotKey = eventClassification.EventSlotKey,
                    EventContentKey = eventClassification.EventContentKey,
                    EventTitle = eventClassification.EventTitle,
                    EventSport = eventClassification.EventSport,
                    EventLeague = eventClassification.EventLeague,
                    EventParticipantsJson = eventClassification.EventParticipantsJson,
                    EventStartUtc = null,
                    EventEndUtc = null,
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    Active = true,
                    LastFetchRunId = fetchRunId,
                });
                newCount++;
            }
        }

        // Anything not claimed this run is no longer in the feed. Deactivate (never delete here) the
        // rows that are still active; already-inactive rows are left untouched.
        var deactivated = new List<ProviderChannel>();
        foreach (var entity in existingChannels)
        {
            if (claimed.Contains(entity.ProviderChannelId) || !entity.Active) continue;
            entity.Active = false;
            toUpdate.Add(entity);
            deactivated.Add(entity);
        }

        // Attach all modified untracked entities explicitly — bypasses EF change detection on large sets.
        if (toUpdate.Count > 0)
            db.ProviderChannels.UpdateRange(toUpdate);

        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Synced {Count} live channel(s) for provider {ProviderId} ({New} new, {Updated} updated, {Deactivated} deactivated, {AdoptedLegacy} adopted by legacy key, {AdoptedFallback} adopted by locator/name).",
            incoming.Count, providerId, newCount, updatedCount, deactivated.Count, adoptedByLegacyKey, adoptedByFallback);

        await WarnOnMassDeactivationAsync(
            providerId, previouslyActive, deactivated.Count(InScope), newCount, adoptedByLegacyKey + adoptedByFallback);
    }

    /// <summary>
    /// Adopts an existing, unclaimed row for an incoming channel when exactly one candidate and
    /// exactly one incoming channel share the tier key. <paramref name="useLocator"/> selects the tier:
    /// stream locator + group, or display name + group.
    /// </summary>
    private static int AdoptUnambiguousMatches(
        List<IncomingChannel> incoming,
        List<ProviderChannel> existingChannels,
        HashSet<string> claimed,
        bool useLocator)
    {
        var unmatched = incoming.Where(x => x.Match is null).ToList();
        if (unmatched.Count == 0)
            return 0;

        static string TierKey(string locatorOrName, string? group) => $"{locatorOrName}\u001f{group}";

        var incomingCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var inc in unmatched)
        {
            var key = TierKey(useLocator ? inc.Locator : inc.Parsed.DisplayName, inc.Parsed.GroupTitle);
            incomingCounts[key] = incomingCounts.GetValueOrDefault(key) + 1;
        }

        var candidates = new Dictionary<string, List<ProviderChannel>>(StringComparer.Ordinal);
        foreach (var e in existingChannels)
        {
            if (claimed.Contains(e.ProviderChannelId)) continue;
            var key = TierKey(
                useLocator ? ProviderChannelNormalizer.BuildStreamLocator(e.StreamUrl) : e.DisplayName,
                e.GroupTitle);
            if (!incomingCounts.ContainsKey(key)) continue;
            if (!candidates.TryGetValue(key, out var list))
                candidates[key] = list = [];
            list.Add(e);
        }

        var adopted = 0;
        foreach (var inc in unmatched)
        {
            var key = TierKey(useLocator ? inc.Locator : inc.Parsed.DisplayName, inc.Parsed.GroupTitle);
            if (incomingCounts[key] != 1) continue;
            if (!candidates.TryGetValue(key, out var list) || list.Count != 1) continue;
            if (!claimed.Add(list[0].ProviderChannelId)) continue;

            inc.Match = list[0];
            adopted++;
        }

        return adopted;
    }

    private async Task WarnOnMassDeactivationAsync(
        string providerId,
        int previouslyActive,
        int deactivatedInScope,
        int newCount,
        int adoptedCount)
    {
        if (previouslyActive < MassChangeMinChannels || deactivatedInScope * 2 <= previouslyActive)
            return;

        logger.LogWarning(
            "Provider {ProviderId}: {Deactivated} of {Previous} active channel(s) were not found in the latest feed ({New} new, {Adopted} adopted). Mapped channels are preserved.",
            providerId, deactivatedInScope, previouslyActive, newCount, adoptedCount);

        var providerName = await db.Providers
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId)
            .Select(x => x.Name)
            .FirstOrDefaultAsync() ?? providerId;

        await PublishSystemEventBestEffortAsync(
            SystemEventSeverity.Warning,
            SystemEventTypes.ProviderLineupMassChange,
            $"Most channels for provider '{providerName}' changed",
            $"{deactivatedInScope} of {previouslyActive} active channels were missing from the latest fetch ({newCount} new, {adoptedCount} matched to existing channels). " +
            "Channels you have mapped are kept even when the provider no longer lists them.",
            providerId: providerId);
    }

    internal static string DeriveStreamKey(string stableKey, string profileId)
    {
        var input = Encoding.UTF8.GetBytes($"{stableKey}:{profileId}");
        var hash = SHA256.HashData(input);
        return Convert.ToBase64String(hash)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=')[..16];
    }

    private async Task PromoteSnapshotAsync(Snapshot newSnapshot, string profileId, CancellationToken cancellationToken)
    {
        var previousActives = await db.Snapshots
            .Where(x => x.ProfileId == profileId && x.Status == "active")
            .ToListAsync(cancellationToken);

        foreach (var old in previousActives)
            old.Status = "archived";

        newSnapshot.Status = "active";
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task<LineupMetricDeltas> ComputeLineupMetricDeltasAsync(
        Snapshot? previousSnapshot,
        IReadOnlyCollection<ChannelIndexEntry> currentEntries,
        CancellationToken cancellationToken)
    {
        if (previousSnapshot is null)
            return new LineupMetricDeltas(currentEntries.Count, 0, 0, 0);

        if (!File.Exists(previousSnapshot.ChannelIndexPath))
            return new LineupMetricDeltas(0, 0, 0, 0);

        var previousByKey = new Dictionary<string, ChannelIndexEntry>(StringComparer.Ordinal);
        await foreach (var entry in ChannelIndexStore.StreamAllAsync(previousSnapshot.ChannelIndexPath, cancellationToken))
            previousByKey.TryAdd(entry.StreamKey, entry);

        var currentByKey = new Dictionary<string, ChannelIndexEntry>(StringComparer.Ordinal);
        foreach (var entry in currentEntries)
            currentByKey.TryAdd(entry.StreamKey, entry);

        var added = 0;
        var renamed = 0;
        var mappingChanges = 0;
        foreach (var (streamKey, current) in currentByKey)
        {
            if (!previousByKey.TryGetValue(streamKey, out var previous))
            {
                added++;
                continue;
            }

            if (!string.Equals(previous.DisplayName, current.DisplayName, StringComparison.Ordinal)
                || !string.Equals(previous.TvgName, current.TvgName, StringComparison.Ordinal))
            {
                renamed++;
            }

            if (!string.Equals(previous.TvgId, current.TvgId, StringComparison.Ordinal)
                || previous.TvgChno != current.TvgChno)
            {
                mappingChanges++;
            }
        }

        var removed = previousByKey.Keys.Count(key => !currentByKey.ContainsKey(key));
        return new LineupMetricDeltas(added, removed, renamed, mappingChanges);
    }

    private async Task PurgeOldSnapshotsAsync(string profileId, CancellationToken cancellationToken)
    {
        var retention = snapshotOptions.Value.RetentionCount;

        var allSnapshots = await db.Snapshots
            .Where(x => x.ProfileId == profileId)
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync(cancellationToken);

        var toDelete = allSnapshots.Skip(retention).ToList();

        // Rebuilds can run minutes apart (a refresh storm, a provider fix followed by retries), which
        // would rotate every pre-incident snapshot out of the newest-N window. Always hold on to the
        // newest snapshot that is at least SafetySnapshotAgeHours old so there is a known-good lineup
        // from before whatever just changed.
        var safetyAgeHours = snapshotOptions.Value.SafetySnapshotAgeHours;
        if (safetyAgeHours > 0)
        {
            var threshold = timeProvider.GetUtcNow().UtcDateTime.AddHours(-safetyAgeHours);
            var safetySnapshot = allSnapshots.FirstOrDefault(x =>
                x.CreatedUtc <= threshold && (x.Status is "active" or "archived"));
            if (safetySnapshot is not null)
                toDelete.Remove(safetySnapshot);
        }

        if (toDelete.Count == 0)
            return;

        foreach (var snapshot in toDelete)
        {
            var dir = GetSnapshotDir(snapshot.SnapshotId);
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete snapshot directory {Dir} — skipping file cleanup.", dir);
            }
        }

        db.Snapshots.RemoveRange(toDelete);
        await db.SaveChangesAsync(cancellationToken);
    }

    private string GetSnapshotDir(string snapshotId)
    {
        var baseDir = snapshotOptions.Value.Directory;
        if (!Path.IsPathRooted(baseDir))
            baseDir = Path.Combine(env.ContentRootPath, baseDir);
        return Path.Combine(baseDir, "m3undle", snapshotId);
    }

    // Observations may leave the instance, so they carry a class of failure and never provider text or URLs.
    internal static string ClassifyProviderFailure(Exception ex) => ex switch
    {
        ProviderParseException => "parse",
        TaskCanceledException or TimeoutException => "timeout",
        HttpRequestException => "http",
        ProviderFetchException when ex.InnerException is HttpRequestException or TaskCanceledException => "http",
        ProviderFetchException => "provider",
        _ => "error",
    };

    private async Task FailFetchRunAsync(FetchRun fetchRun, string errorSummary)
    {
        fetchRun.FinishedUtc = DateTime.UtcNow;
        fetchRun.Status = "fail";
        fetchRun.ErrorSummary = errorSummary;
        // Use CancellationToken.None — must persist even if run was cancelled
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task PublishProviderBackOnlineIfNeededAsync(Provider provider, CancellationToken cancellationToken)
    {
        try
        {
            var hasFailure = await eventService.HasEventAsync(
                SystemEventTypes.ProviderFetchFailed,
                providerId: provider.ProviderId,
                ct: cancellationToken);
            if (!hasFailure)
                return;

            var hasRecovery = await eventService.HasEventAsync(
                SystemEventTypes.ProviderBackOnline,
                providerId: provider.ProviderId,
                ct: cancellationToken);
            if (hasRecovery)
                return;

            await eventService.PublishAsync(
                SystemEventSeverity.Info,
                SystemEventTypes.ProviderBackOnline,
                $"Provider '{provider.Name}' is back online",
                providerId: provider.ProviderId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to publish ProviderBackOnline event for provider {ProviderId}.", provider.ProviderId);
        }
    }

    private async Task PublishSystemEventBestEffortAsync(
        SystemEventSeverity severity,
        string eventType,
        string title,
        string? detail = null,
        string? providerId = null,
        string? integrationId = null)
    {
        try
        {
            await eventService.PublishAsync(severity, eventType, title, detail, providerId, integrationId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to publish system event {EventType}.", eventType);
        }
    }
}
