using M3Undle.Core.M3u;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>
/// Keeps published Xtream numeric IDs from moving. An ID only one item wants is stable already, so
/// only items that compete for an ID are stored: the one published first keeps it.
/// </summary>
public static class XtreamIdReservations
{
    public const string StreamKind = "stream";
    public const string SeriesKind = "series";

    public static async Task<Dictionary<string, int>> LoadAsync(
        ApplicationDbContext db,
        string profileId,
        string kind,
        CancellationToken cancellationToken)
    {
        var rows = await db.XtreamIdAssignments
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Kind == kind)
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(x => x.Identity, x => x.NumericId, StringComparer.Ordinal);
    }

    /// <summary>Tracks the rows the new lineup needs. The caller saves them.</summary>
    public static async Task UpdateAsync(
        ApplicationDbContext db,
        string profileId,
        IReadOnlyList<ChannelIndexEntry> entries,
        string? previousIndexPath,
        CancellationToken cancellationToken)
    {
        var previousKeys = new List<string>();
        var previousSeries = new HashSet<string>(StringComparer.Ordinal);
        if (previousIndexPath is not null && File.Exists(previousIndexPath))
        {
            await foreach (var entry in ChannelIndexStore.StreamAllAsync(previousIndexPath, cancellationToken))
            {
                previousKeys.Add(entry.StreamKey);
                if (SeriesIdentity(entry) is { } identity)
                    previousSeries.Add(identity);
            }
        }

        await UpdateKindAsync(db, profileId, StreamKind,
            entries.Select(x => x.StreamKey), previousKeys, cancellationToken);
        await UpdateKindAsync(db, profileId, SeriesKind,
            entries.Select(SeriesIdentity).OfType<string>(), previousSeries, cancellationToken);
    }

    private static string? SeriesIdentity(ChannelIndexEntry entry) =>
        LiveClassifier.ClassifyContent(entry.StreamUrl) == "series"
            ? XtreamSeriesNaming.Identity(XtreamSeriesNaming.Title(entry.TvgName, entry.DisplayName))
            : null;

    private static async Task UpdateKindAsync(
        ApplicationDbContext db,
        string profileId,
        string kind,
        IEnumerable<string> identities,
        IEnumerable<string> previousIdentities,
        CancellationToken cancellationToken)
    {
        var stored = await LoadAsync(db, profileId, kind, cancellationToken);
        var current = identities.ToHashSet(StringComparer.Ordinal);

        // What clients were given by the lineup being replaced.
        var published = XtreamStreamIdCache.BuildAssignment(previousIdentities, stored);
        var keep = new Dictionary<string, int>(stored, StringComparer.Ordinal);
        foreach (var (identity, id) in published.KeyToId)
        {
            if (current.Contains(identity))
                keep.TryAdd(identity, id);
        }

        var next = XtreamStreamIdCache.BuildAssignment(current, keep);
        var contested = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (identity, id) in next.KeyToId)
        {
            var preferred = XtreamStreamIdCache.ToStreamId(identity);
            if (id == preferred)
                continue;

            contested.Add(identity);
            if (next.IdToKey.TryGetValue(preferred, out var holder))
                contested.Add(holder);
        }

        foreach (var identity in contested.Where(x => !stored.ContainsKey(x)))
        {
            db.XtreamIdAssignments.Add(new XtreamIdAssignment
            {
                ProfileId = profileId,
                Kind = kind,
                NumericId = next.KeyToId[identity],
                Identity = identity,
            });
        }
    }
}
