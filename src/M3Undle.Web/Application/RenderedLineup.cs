using M3Undle.Core.M3u;
using M3Undle.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

public sealed record RenderedLineupChannel(
    string StreamKey,
    string DisplayName,
    string? TvgId,
    string? TvgName,
    string? LogoUrl,
    string? GroupTitle,
    int? TvgChno,
    string StreamUrl,
    string ContentType,
    string? UrlName = null);

public sealed record RenderedLineup(
    string SnapshotId,
    string ProfileId,
    DateTime SnapshotCreatedUtc,
    string ChannelIndexPath,
    string? XmltvPath,
    IReadOnlyList<RenderedLineupChannel> Channels)
{
    /// <summary>
    /// Whether the user put this profile's groups in order. <see cref="Channels"/> then already has the
    /// order to show; otherwise a playlist is sorted by channel number.
    /// </summary>
    public bool HasChosenOrder { get; init; }
}

public interface ILineupRenderer
{
    Task<RenderedLineup?> TryRenderActiveLineupAsync(string? profileId, CancellationToken cancellationToken);
}

public sealed class ActiveSnapshotLineupRenderer(ApplicationDbContext db) : ILineupRenderer
{
    public async Task<RenderedLineup?> TryRenderActiveLineupAsync(string? profileId, CancellationToken cancellationToken)
    {
        var snapshots = db.Snapshots
            .AsNoTracking()
            .Where(x => x.Status == "active");
        if (!string.IsNullOrWhiteSpace(profileId))
            snapshots = snapshots.Where(x => x.ProfileId == profileId);

        var snapshot = await snapshots
            .OrderByDescending(x => x.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.ChannelIndexPath))
            return null;

        if (!File.Exists(snapshot.ChannelIndexPath))
            throw new IOException("Active snapshot channel index path does not exist.");

        var channels = new List<RenderedLineupChannel>();
        await foreach (var entry in ChannelIndexStore.StreamAllAsync(snapshot.ChannelIndexPath, cancellationToken))
        {
            var contentType = LiveClassifier.ClassifyContent(entry.StreamUrl) switch
            {
                "vod" => "vod",
                "series" => "series",
                _ => "live",
            };

            channels.Add(new RenderedLineupChannel(
                StreamKey: entry.StreamKey,
                DisplayName: entry.DisplayName,
                TvgId: entry.TvgId,
                TvgName: entry.TvgName,
                LogoUrl: entry.LogoUrl,
                GroupTitle: entry.GroupTitle,
                TvgChno: entry.TvgChno,
                StreamUrl: entry.StreamUrl,
                ContentType: contentType,
                UrlName: entry.UrlName));
        }

        var hasChosenOrder =
            await db.ProfileSharedGroups.AnyAsync(x => x.ProfileId == snapshot.ProfileId, cancellationToken)
            || await db.ProfileGroupFilters.AnyAsync(x => x.ProfileId == snapshot.ProfileId && x.Position != null, cancellationToken)
            || await db.ProfileCustomGroups.AnyAsync(x => x.ProfileId == snapshot.ProfileId && x.Position != null, cancellationToken);

        return new RenderedLineup(
            SnapshotId: snapshot.SnapshotId,
            ProfileId: snapshot.ProfileId,
            SnapshotCreatedUtc: snapshot.CreatedUtc,
            ChannelIndexPath: snapshot.ChannelIndexPath,
            XmltvPath: snapshot.XmltvPath,
            Channels: channels) { HasChosenOrder = hasChosenOrder };
    }
}
