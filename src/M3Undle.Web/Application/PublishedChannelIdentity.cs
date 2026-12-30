using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>
/// Gives each published live channel a stored stream key. The key is derived once; after that the
/// stored one is used, so a changed provider URL, credential, channel name or group name does not
/// change the URL a client has cached. The end of the URL is kept too: the server ignores it, but
/// some players identify a channel by its whole URL. Movies and episodes keep their derived keys.
/// </summary>
public static class PublishedChannelIdentity
{
    public const string LineupPlacement = "lineup";

    public static string CustomGroupPlacement(string customGroupId) => CustomGroupPrefix + customGroupId;

    /// <summary>The custom group a placement refers to; null for the provider-group lineup.</summary>
    public static string? CustomGroupIdOf(string? placementKey) =>
        placementKey?.StartsWith(CustomGroupPrefix, StringComparison.Ordinal) == true
            ? placementKey[CustomGroupPrefix.Length..]
            : null;

    internal const string CustomGroupPrefix = "custom:";

    /// <summary>
    /// Replaces the derived keys in <paramref name="entries"/> with the published ones and tracks the
    /// rows that record them. The caller saves the changes.
    /// </summary>
    public static async Task ApplyAsync(
        ApplicationDbContext db,
        string profileId,
        List<ChannelIndexEntry> entries,
        string? previousIndexPath,
        bool catalogFromCache,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var rows = await db.CanonicalChannels
            .Include(x => x.StreamKeys)
            .Where(x => x.ProfileId == profileId && x.OriginProviderChannelId != null)
            .ToListAsync(cancellationToken);
        var byAnchor = rows.ToDictionary(x => (x.OriginProviderChannelId!, x.PlacementKey!));

        // Which provider channel each stored key belongs to.
        var owners = new Dictionary<string, (string ProviderChannelId, string ChannelId)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            foreach (var key in row.StreamKeys)
                owners[key.Value] = (row.OriginProviderChannelId!, row.ChannelId);
        }

        var (previousByPlacement, previousByGroup, previousUrlNames) = await ReadPreviousKeysAsync(previousIndexPath, cancellationToken);

        // The lineup placement goes first so that it owns a key shared with a custom group.
        var live = Enumerable.Range(0, entries.Count)
            .Where(i => entries[i].ProviderChannelId.Length > 0 && entries[i].PlacementKey is not null)
            .OrderBy(i => entries[i].PlacementKey == LineupPlacement ? 0 : 1)
            .ToList();

        // Stored and already-published keys are settled before anything new is derived.
        var keys = new Dictionary<int, string>();
        foreach (var i in live)
        {
            var entry = entries[i];
            if (byAnchor.TryGetValue((entry.ProviderChannelId, entry.PlacementKey!), out var row)
                && row.StreamKeys.FirstOrDefault() is { } stored)
            {
                keys[i] = stored.Value;
            }
            else if (previousByPlacement.TryGetValue((entry.ProviderChannelId, entry.PlacementKey!), out var published)
                     || previousByGroup.TryGetValue((entry.ProviderChannelId, entry.GroupTitle), out published))
            {
                keys[i] = published;
            }
        }

        var taken = owners.ToDictionary(x => x.Key, x => x.Value.ProviderChannelId, StringComparer.Ordinal);
        foreach (var (i, key) in keys)
            taken.TryAdd(key, entries[i].ProviderChannelId);

        foreach (var i in live)
        {
            if (keys.ContainsKey(i))
                continue;

            var providerChannelId = entries[i].ProviderChannelId;
            var key = entries[i].StreamKey;
            for (var occurrence = 2;
                 taken.TryGetValue(key, out var other) && other != providerChannelId;
                 occurrence++)
            {
                key = SnapshotBuilder.DeriveStreamKey($"{entries[i].StreamKey}\u001f{occurrence}", profileId);
            }

            taken[key] = providerChannelId;
            keys[i] = key;
        }

        foreach (var i in live)
        {
            var entry = entries[i];
            var key = keys[i];
            var anchor = (entry.ProviderChannelId, entry.PlacementKey!);

            if (!byAnchor.TryGetValue(anchor, out var row))
            {
                // Another placement already stores this key, so this one shares it.
                if (owners.TryGetValue(key, out var owner))
                {
                    entries[i] = entry with
                    {
                        StreamKey = key,
                        ChannelId = owner.ProviderChannelId == entry.ProviderChannelId ? owner.ChannelId : null,
                    };
                    continue;
                }

                row = new CanonicalChannel
                {
                    ChannelId = Guid.NewGuid().ToString(),
                    ProfileId = profileId,
                    OriginProviderChannelId = entry.ProviderChannelId,
                    PlacementKey = entry.PlacementKey,
                    Enabled = true,
                    EventPolicy = string.Empty,
                    CreatedUtc = nowUtc,
                    UpdatedUtc = nowUtc,
                };
                db.CanonicalChannels.Add(row);
                byAnchor[anchor] = row;
            }

            if (row.StreamKeys.Count == 0 && !owners.ContainsKey(key))
            {
                db.StreamKeys.Add(new StreamKey
                {
                    Value = key,
                    ProfileId = profileId,
                    ChannelId = row.ChannelId,
                    Channel = row,
                    CreatedUtc = nowUtc,
                });
                owners[key] = (entry.ProviderChannelId, row.ChannelId);
            }

            if (row.DisplayName != entry.DisplayName || row.ChannelNumber != entry.TvgChno
                || row.GroupName != entry.GroupTitle || row.LogoUrl != entry.LogoUrl || row.TvgId != entry.TvgId)
            {
                row.DisplayName = entry.DisplayName;
                row.ChannelNumber = entry.TvgChno;
                row.GroupName = entry.GroupTitle;
                row.LogoUrl = entry.LogoUrl;
                row.TvgId = entry.TvgId;
                row.UpdatedUtc = nowUtc;
            }

            entries[i] = entry with { StreamKey = key, ChannelId = row.ChannelId };
        }

        foreach (var i in live)
        {
            var entry = entries[i];
            if (previousUrlNames.TryGetValue(entry.StreamKey, out var urlName)
                && urlName != M3uSerializer.BuildLivePlaybackTail(entry.StreamUrl))
            {
                entries[i] = entry with { UrlName = urlName };
            }
        }

        if (catalogFromCache)
            await KeepCatalogKeysAsync(entries, previousIndexPath, cancellationToken);

        await RemoveOrphanedAsync(db, profileId, rows, cancellationToken);
    }

    // The stored catalog does not hold every input to the movie and episode key derivation, so a
    // build from it keeps the key already published for the same item.
    private static async Task KeepCatalogKeysAsync(
        List<ChannelIndexEntry> entries,
        string? previousIndexPath,
        CancellationToken cancellationToken)
    {
        if (previousIndexPath is null || !File.Exists(previousIndexPath))
            return;

        var published = new Dictionary<(string, string?, string), string>();
        await foreach (var entry in ChannelIndexStore.StreamAllAsync(previousIndexPath, cancellationToken))
        {
            if (entry.ProviderChannelId.Length == 0)
                published.TryAdd((entry.StreamUrl, entry.GroupTitle, entry.DisplayName), entry.StreamKey);
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.ProviderChannelId.Length == 0
                && published.TryGetValue((entry.StreamUrl, entry.GroupTitle, entry.DisplayName), out var key))
            {
                entries[i] = entry with { StreamKey = key };
            }
        }
    }

    // A row goes once its provider channel has been purged and no other source can play it.
    private static async Task RemoveOrphanedAsync(
        ApplicationDbContext db,
        string profileId,
        IReadOnlyList<CanonicalChannel> rows,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return;

        var orphanedIds = await db.CanonicalChannels
            .Where(x => x.ProfileId == profileId
                        && x.OriginProviderChannelId != null
                        && !x.ChannelSources.Any()
                        && !db.ProviderChannels.Any(p => p.ProviderChannelId == x.OriginProviderChannelId))
            .Select(x => x.ChannelId)
            .ToListAsync(cancellationToken);

        if (orphanedIds.Count == 0)
            return;

        var orphaned = orphanedIds.ToHashSet(StringComparer.Ordinal);
        db.CanonicalChannels.RemoveRange(rows.Where(x => orphaned.Contains(x.ChannelId)));
    }

    private static async Task<(
        Dictionary<(string, string), string> ByPlacement,
        Dictionary<(string, string?), string> ByGroup,
        Dictionary<string, string> UrlNames)>
        ReadPreviousKeysAsync(string? indexPath, CancellationToken cancellationToken)
    {
        var byPlacement = new Dictionary<(string, string), string>();
        var byGroup = new Dictionary<(string, string?), string>();
        var urlNames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (indexPath is null || !File.Exists(indexPath))
            return (byPlacement, byGroup, urlNames);

        await foreach (var entry in ChannelIndexStore.StreamAllAsync(indexPath, cancellationToken))
        {
            if (entry.ProviderChannelId.Length == 0)
                continue;

            if (entry.PlacementKey is not null)
                byPlacement.TryAdd((entry.ProviderChannelId, entry.PlacementKey), entry.StreamKey);
            byGroup.TryAdd((entry.ProviderChannelId, entry.GroupTitle), entry.StreamKey);
            if ((entry.UrlName ?? M3uSerializer.BuildLivePlaybackTail(entry.StreamUrl)) is { } urlName)
                urlNames.TryAdd(entry.StreamKey, urlName);
        }

        return (byPlacement, byGroup, urlNames);
    }
}
