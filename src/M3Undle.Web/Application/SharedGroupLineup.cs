using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>Turns the shared groups a profile uses into channels for its lineup.</summary>
internal static class SharedGroupLineup
{
    /// <param name="Order">Place in the group by provider channel, for the channels that were given one.</param>
    /// <param name="Standins">The backup a channel plays from when its own provider channel is not in this build.</param>
    internal sealed record Selection(
        string SharedGroupId,
        string Title,
        int Position,
        SnapshotBuilder.GroupFilterConfig Config,
        List<SnapshotBuilder.PendingChannel> Pending,
        IReadOnlyDictionary<string, int> Order,
        IReadOnlyDictionary<string, string> Standins);

    /// <summary>
    /// The groups in the order they were added to the profile, which decides who keeps a number that two of
    /// them want. A channel is left out when neither it nor a backup comes from one of the profile's providers.
    /// </summary>
    internal static async Task<List<Selection>> LoadAsync(
        ApplicationDbContext db,
        string profileId,
        IReadOnlySet<string> contributing,
        CancellationToken cancellationToken)
    {
        var used = await db.ProfileSharedGroups
            .AsNoTracking()
            .Include(x => x.SharedGroup)
            .Where(x => x.ProfileId == profileId)
            .OrderBy(x => x.CreatedUtc)
            .ThenBy(x => x.Position)
            .ThenBy(x => x.SharedGroupId)
            .ToListAsync(cancellationToken);
        if (used.Count == 0)
            return [];

        var groupIds = used.Select(x => x.SharedGroupId).ToList();
        var channels = (await db.SharedGroupChannels
            .AsNoTracking()
            .Include(x => x.ProviderChannel)
            .Include(x => x.Sources).ThenInclude(x => x.ProviderChannel)
            .Where(x => groupIds.Contains(x.SharedGroupId) && x.State == LineupReviewSemantics.ChannelStateIncluded)
            .AsSplitQuery()
            .ToListAsync(cancellationToken))
            .ToLookup(x => x.SharedGroupId, StringComparer.Ordinal);

        // A provider that is linked but not in this build is disabled for now, and its channels keep their own details.
        var linked = (await db.ProfileProviders
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Enabled)
            .Select(x => x.ProviderId)
            .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var result = new List<Selection>(used.Count);
        foreach (var use in used)
        {
            var group = use.SharedGroup;
            var key = SnapshotBuilder.CustomGroupKeyPrefix + group.SharedGroupId;
            var pending = new List<SnapshotBuilder.PendingChannel>();
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            var standins = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var row in channels[group.SharedGroupId])
            {
                var own = row.ProviderChannel;
                var data = SnapshotBuilder.ToBuildData(own, key);
                if (!IsUsable(own, contributing))
                {
                    var standin = row.Sources
                        .OrderBy(x => x.Priority)
                        .Select(x => x.ProviderChannel)
                        .FirstOrDefault(x => IsUsable(x, contributing));
                    if (standin is null)
                        continue;

                    // The published channel stays tied to its own provider channel, so its stream key does not
                    // change when that one comes back.
                    if (!linked.Contains(own.ProviderId))
                        data = SnapshotBuilder.ToBuildData(standin, key) with { ProviderChannelId = own.ProviderChannelId };
                    data = data with { StreamUrl = standin.StreamUrl, ProviderId = standin.ProviderId };
                    standins[own.ProviderChannelId] = standin.ProviderChannelId;
                }

                if (data.IsPlaceholder)
                    continue;

                pending.Add(new SnapshotBuilder.PendingChannel(
                    group.DisplayName, data, row.ChannelNumber, row.TvgIdOverride, row.DisplayNameOverride));
                if (row.Position is int position)
                    order[own.ProviderChannelId] = position;
            }

            result.Add(new Selection(
                group.SharedGroupId,
                group.DisplayName,
                use.Position,
                new SnapshotBuilder.GroupFilterConfig(
                    group.SharedGroupId, group.DisplayName, group.AutoNumStart, group.AutoNumEnd, SortOverride: null),
                pending,
                order,
                standins));
        }

        return result;
    }

    private static bool IsUsable(ProviderChannel channel, IReadOnlySet<string> contributing) =>
        channel.Active && !string.IsNullOrWhiteSpace(channel.StreamUrl) && contributing.Contains(channel.ProviderId);
}
