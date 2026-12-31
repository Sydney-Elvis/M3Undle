using M3Undle.Core.M3u;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>What a profile takes from its providers' movies, and separately from their series.</summary>
public static class CatalogModes
{
    public const string All = "all";
    public const string Picked = "picked";
    public const string Off = "off";

    public static bool IsValid(string? mode) => mode is All or Picked or Off;
}

/// <summary>
/// The movies and series a profile publishes. The provider's own switches still come first. Picks are what to include,
/// so a category the provider adds later stays out until someone picks it.
/// </summary>
internal sealed record CatalogSelection(
    string MoviesMode,
    string SeriesMode,
    IReadOnlySet<(string ProviderId, string Name, string ContentType)> Picked)
{
    public static async Task<CatalogSelection> LoadAsync(ApplicationDbContext db, string profileId, CancellationToken ct)
    {
        var modes = await db.Profiles
            .Where(x => x.ProfileId == profileId)
            .Select(x => new { x.MoviesMode, x.SeriesMode })
            .SingleAsync(ct);
        var picked = await db.ProfileCatalogGroupFilters
            .Where(x => x.ProfileId == profileId && x.Decision == LineupReviewSemantics.GroupDecisionInclude)
            .Select(x => new { x.ProviderGroup.ProviderId, x.ProviderGroup.RawName, x.ProviderGroup.ContentType })
            .ToListAsync(ct);
        return new CatalogSelection(modes.MoviesMode, modes.SeriesMode, picked.Select(x => (x.ProviderId, x.RawName, x.ContentType)).ToHashSet());
    }

    /// <summary>The part of a provider's catalog that this profile publishes.</summary>
    public SnapshotBuilder.LineupProvider Apply(Provider provider, IReadOnlyList<ParsedProviderChannel> catalog)
    {
        var movies = provider.IncludeVod && Uses(MoviesMode, provider.ProviderId, "vod");
        var series = provider.IncludeSeries && Uses(SeriesMode, provider.ProviderId, "series");
        if ((movies && MoviesMode == CatalogModes.Picked) || (series && SeriesMode == CatalogModes.Picked))
            catalog = catalog.Where(x => Includes(provider.ProviderId, x)).ToList();

        return new SnapshotBuilder.LineupProvider(provider.ProviderId, movies, series, catalog);
    }

    private bool Uses(string mode, string providerId, string contentType) => mode switch
    {
        CatalogModes.Off => false,
        CatalogModes.Picked => Picked.Any(x => x.ProviderId == providerId && x.ContentType == contentType),
        _ => true,
    };

    private bool Includes(string providerId, ParsedProviderChannel item)
    {
        var contentType = LiveClassifier.ClassifyContent(item.StreamUrl);
        var mode = contentType == "series" ? SeriesMode : MoviesMode;
        return mode != CatalogModes.Picked
               || Picked.Contains((providerId, SnapshotBuilder.CatalogGroupTitle(item.GroupTitle, contentType)!, contentType));
    }
}
