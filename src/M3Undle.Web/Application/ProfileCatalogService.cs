using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>Chooses which movie and series categories a profile publishes.</summary>
public sealed class ProfileCatalogService(IServiceScopeFactory scopeFactory, IRefreshTrigger refreshTrigger)
{
    public const string ProfileMissing = "Profile not found.";

    public async Task<ProfileCatalogDto?> GetAsync(string profileId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var profile = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(x => x.ProfileId == profileId, ct);
        if (profile is null)
            return null;

        var picks = await db.ProfileCatalogGroupFilters
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.Decision == LineupReviewSemantics.GroupDecisionInclude)
            .ToDictionaryAsync(x => x.ProviderGroupId, x => x.UpdatedUtc, ct);
        DateTime? savedUtc = picks.Count > 0 ? picks.Values.Max() : null;

        var linked = db.ProfileProviders.Where(x => x.ProfileId == profileId && x.Enabled).Select(x => x.ProviderId);
        var picked = db.ProfileCatalogGroupFilters.Where(x => x.ProfileId == profileId).Select(x => x.ProviderGroupId);
        var groups = await db.ProviderGroups
            .AsNoTracking()
            .Where(x => (x.ContentType == "vod" || x.ContentType == "series")
                        && linked.Contains(x.ProviderId)
                        && (x.Active || picked.Contains(x.ProviderGroupId)))
            .Select(x => new
            {
                x.ProviderGroupId, ProviderName = x.Provider.Name, x.RawName, x.ContentType, x.FirstSeenUtc,
                Titles = x.CatalogItems.Count(i => i.Active),
                Available = x.Active && x.Provider.Enabled && (x.ContentType == "vod" ? x.Provider.IncludeVod : x.Provider.IncludeSeries),
            })
            .ToListAsync(ct);

        return new ProfileCatalogDto(profile.MoviesMode, profile.SeriesMode, groups
            .Select(x => new ProfileCatalogCategoryDto(
                x.ProviderGroupId, x.ProviderName, x.RawName, x.ContentType, x.Titles,
                picks.ContainsKey(x.ProviderGroupId), savedUtc is { } saved && x.FirstSeenUtc > saved, x.Available))
            .Where(x => x.Available || x.Picked)
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ContentType, StringComparer.Ordinal)
            .ToList());
    }

    /// <summary>Saves the choice and updates the profile's lineup. Returns an error to show, or null.</summary>
    public async Task<string?> SetAsync(string profileId, SetProfileCatalogRequest request, CancellationToken ct)
    {
        if (!CatalogModes.IsValid(request.MoviesMode) || !CatalogModes.IsValid(request.SeriesMode))
            return "Movies and series must each be 'all', 'picked' or 'off'.";

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var profile = await db.Profiles.SingleOrDefaultAsync(x => x.ProfileId == profileId, ct);
        if (profile is null)
            return ProfileMissing;

        var wanted = request.ProviderGroupIds.ToHashSet(StringComparer.Ordinal);
        var allowed = (await db.ProviderGroups
            .Where(x => (x.ContentType == "vod" || x.ContentType == "series")
                        && x.Provider.ProfileProviders.Any(p => p.ProfileId == profileId))
            .Select(x => x.ProviderGroupId)
            .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        if (!wanted.IsSubsetOf(allowed))
            return "Some of the categories are not from this profile's providers. Reload and try again.";

        var now = DateTime.UtcNow;
        // Picks of a provider that is not in the profile right now are kept for when it comes back.
        var rows = await db.ProfileCatalogGroupFilters.Where(x => x.ProfileId == profileId).ToListAsync(ct);
        db.ProfileCatalogGroupFilters.RemoveRange(rows.Where(x => allowed.Contains(x.ProviderGroupId) && !wanted.Contains(x.ProviderGroupId)));
        foreach (var row in rows.Where(x => wanted.Contains(x.ProviderGroupId)))
        {
            row.Decision = LineupReviewSemantics.GroupDecisionInclude;
            row.UpdatedUtc = now;
        }

        db.ProfileCatalogGroupFilters.AddRange(wanted.Except(rows.Select(x => x.ProviderGroupId)).Select(x => new ProfileCatalogGroupFilter
        {
            ProfileCatalogGroupFilterId = Guid.NewGuid().ToString(), ProfileId = profileId, ProviderGroupId = x,
            Decision = LineupReviewSemantics.GroupDecisionInclude, CreatedUtc = now, UpdatedUtc = now,
        }));
        profile.MoviesMode = request.MoviesMode;
        profile.SeriesMode = request.SeriesMode;
        profile.UpdatedUtc = now;
        await db.SaveChangesAsync(ct);

        refreshTrigger.QueueProfileUpdate([profileId]);
        return null;
    }
}
