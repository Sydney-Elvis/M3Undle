using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>Keeps shared groups in step with what providers offer.</summary>
internal static class SharedGroupMaintenance
{
    /// <summary>
    /// Adds new channels of the linked provider groups. In an auto-update group, a channel still waiting for
    /// review is looked at again, because an event channel may get its event later. The caller saves.
    /// </summary>
    internal static async Task SyncLinkedChannelsAsync(
        ApplicationDbContext db,
        string? providerId,
        string? sharedGroupId,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        var groups = await db.SharedGroups
            .Include(x => x.Channels)
            .Where(x => (sharedGroupId == null || x.SharedGroupId == sharedGroupId)
                        && x.ProviderLinks.Any(l => providerId == null || l.ProviderGroup.ProviderId == providerId))
            .ToListAsync(cancellationToken);

        foreach (var group in groups)
        {
            var offered = await db.ProviderChannels
                .AsNoTracking()
                .Where(x => (providerId == null || x.ProviderId == providerId)
                            && x.Active && x.ContentType == "live" && !x.IsPlaceholder
                            && db.SharedGroupProviderLinks.Any(l => l.SharedGroupId == group.SharedGroupId && l.ProviderGroupId == x.ProviderGroupId))
                .ToListAsync(cancellationToken);

            var rows = group.Channels.ToDictionary(x => x.ProviderChannelId, StringComparer.Ordinal);
            foreach (var channel in offered)
            {
                if (!rows.TryGetValue(channel.ProviderChannelId, out var row))
                {
                    db.SharedGroupChannels.Add(new SharedGroupChannel
                    {
                        SharedGroupChannelId = Guid.NewGuid().ToString(),
                        SharedGroupId = group.SharedGroupId,
                        ProviderChannelId = channel.ProviderChannelId,
                        State = StateForNew(group, channel),
                        CreatedUtc = nowUtc,
                        UpdatedUtc = nowUtc,
                    });
                }
                else if (row.State == LineupReviewSemantics.ChannelStatePending
                         && StateForNew(group, channel) is var state && state != row.State)
                {
                    row.State = state;
                    row.UpdatedUtc = nowUtc;
                }
            }
        }
    }

    private static string StateForNew(SharedGroup group, ProviderChannel channel)
    {
        if (LineupReviewSemantics.NormalizeGroupMode(group.ChannelMode) == LineupReviewSemantics.GroupModeManualReview)
            return LineupReviewSemantics.ChannelStatePending;

        var hasEvent = !string.IsNullOrWhiteSpace(channel.EventContentKey);
        var add = (!channel.IsEvent && !hasEvent)
            || LineupReviewSemantics.ShouldAutoAddAll(group.TrackingPolicy)
            || (LineupReviewSemantics.ShouldAutoAddPopulated(group.TrackingPolicy) && hasEvent)
            || (LineupReviewSemantics.ShouldAutoAddMatching(group.TrackingPolicy)
                && LineupReviewSemantics.MatchesTrackingKeywords(
                    group.TrackingKeywords, channel.DisplayName, channel.GroupTitle, channel.EventContentKey));
        return add ? LineupReviewSemantics.ChannelStateIncluded : LineupReviewSemantics.ChannelStatePending;
    }

    /// <summary>
    /// Prepares shared groups for the deletion of a provider. A channel with a backup from another provider
    /// moves over to it and keeps its name, number and stream keys; the others leave the group.
    /// </summary>
    internal static async Task ReleaseProviderAsync(ApplicationDbContext db, string providerId, CancellationToken cancellationToken)
    {
        var affected = await db.SharedGroupChannels
            .Include(x => x.Sources)
            .Where(x => x.ProviderChannel.ProviderId == providerId || x.Sources.Any(s => s.ProviderChannel.ProviderId == providerId))
            .ToListAsync(cancellationToken);
        var ids = affected.Select(x => x.SharedGroupChannelId).ToList();
        var leaving = await db.SharedGroupChannels
            .Where(x => ids.Contains(x.SharedGroupChannelId) && x.ProviderChannel.ProviderId == providerId)
            .Select(x => new { x.ProviderChannelId, x.ProviderChannel.DisplayName })
            .Union(db.SharedGroupChannelSources
                .Where(x => x.ProviderChannel.ProviderId == providerId)
                .Select(x => new { x.ProviderChannelId, x.ProviderChannel.DisplayName }))
            .ToDictionaryAsync(x => x.ProviderChannelId, x => x.DisplayName, StringComparer.Ordinal, cancellationToken);

        foreach (var row in affected)
        {
            var kept = row.Sources.Where(x => !leaving.ContainsKey(x.ProviderChannelId)).OrderBy(x => x.Priority).ToList();
            var origin = row.ProviderChannelId;

            if (leaving.TryGetValue(origin, out var name))
            {
                var successor = kept.FirstOrDefault()?.ProviderChannelId;
                if (successor is null
                    || await db.SharedGroupChannels.AnyAsync(
                        x => x.SharedGroupId == row.SharedGroupId && x.ProviderChannelId == successor, cancellationToken))
                {
                    db.SharedGroupChannelSources.RemoveRange(row.Sources.ToList());
                    db.SharedGroupChannels.Remove(row);
                    continue;
                }

                row.ProviderChannelId = successor;
                row.DisplayNameOverride ??= name;

                var placement = PublishedChannelIdentity.CustomGroupPlacement(row.SharedGroupId);
                var published = await db.CanonicalChannels
                    .Where(x => x.PlacementKey == placement
                                && (x.OriginProviderChannelId == origin || x.OriginProviderChannelId == successor))
                    .ToListAsync(cancellationToken);
                foreach (var channel in published.Where(x => x.OriginProviderChannelId == origin
                             && !published.Any(o => o.ProfileId == x.ProfileId && o.OriginProviderChannelId == successor)).ToList())
                    channel.OriginProviderChannelId = successor;
            }

            // One source left is the channel's own, which is not stored.
            db.SharedGroupChannelSources.RemoveRange(kept.Count > 1 ? row.Sources.Except(kept).ToList() : [.. row.Sources]);
        }

        db.SharedGroupProviderLinks.RemoveRange(
            await db.SharedGroupProviderLinks.Where(x => x.ProviderGroup.ProviderId == providerId).ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }
}
