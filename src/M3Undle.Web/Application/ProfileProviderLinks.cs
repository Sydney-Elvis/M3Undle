using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>
/// Writes a provider's profile bindings. <see cref="ProfileProvider.Priority"/> orders the providers
/// within one profile: a new binding goes last, and an existing binding keeps its place.
/// </summary>
public static class ProfileProviderLinks
{
    /// <summary>The profiles a call to <see cref="ApplyAsync"/> linked and unlinked.</summary>
    public sealed record Changes(IReadOnlyCollection<string> Added, IReadOnlyCollection<string> Removed);

    /// <summary>
    /// The order of one profile's providers. Older installs often have equal priorities, so ties need a
    /// fixed rule. The links must be loaded with their provider.
    /// </summary>
    public static IEnumerable<ProfileProvider> InOrder(IEnumerable<ProfileProvider> links) =>
        links.OrderBy(x => x.Priority)
            .ThenBy(x => x.Provider.CreatedUtc)
            .ThenBy(x => x.ProviderId, StringComparer.Ordinal);

    /// <summary>
    /// Brings published lineups in line with an edited provider. It is downloaded when it was just enabled,
    /// as its stored data may be old, or when it is linked in the same edit that changed what it serves.
    /// </summary>
    public static void QueueUpdate(
        IRefreshTrigger trigger, string providerId, bool wasEnabled, bool isEnabled, Changes? links = null, bool sourceChanged = false)
    {
        string[] profileIds = links is null ? [] : [.. links.Added, .. links.Removed];

        if (isEnabled && (!wasEnabled || (sourceChanged && links?.Added.Count > 0)))
            trigger.QueueProfileUpdate(profileIds, [providerId]);
        else if (isEnabled && profileIds.Length > 0)
            trigger.QueueProfileUpdate(profileIds);
        else if (wasEnabled && !isEnabled)
            trigger.QueueBuild();
    }

    /// <summary>Whether an unsaved edit changes what the provider's stored data would contain.</summary>
    public static bool IsSourceChanged(ApplicationDbContext db, Provider provider) =>
        db.Entry(provider).Properties.Any(x => x.IsModified && x.Metadata.Name is
            nameof(Provider.PlaylistUrl) or nameof(Provider.XmltvUrl) or nameof(Provider.HeadersJson) or nameof(Provider.UserAgent)
            or nameof(Provider.XtreamBaseUrl) or nameof(Provider.XtreamUsername) or nameof(Provider.XtreamIncludeXmltv)
            or nameof(Provider.IncludeVod) or nameof(Provider.IncludeSeries));

    /// <summary>
    /// Providers that must be downloaded before a profile can use them: never synced, or missing the
    /// channels of a group this profile does not exclude, because a sync skips groups no profile wants.
    /// </summary>
    public static IQueryable<Provider> WhereDownloadNeeded(ApplicationDbContext db, string? profileId) =>
        db.Providers.Where(p =>
            !db.FetchRuns.Any(r => r.ProviderId == p.ProviderId && r.Type == "snapshot" && r.Status == "ok")
            || db.ProviderGroups.Any(g =>
                g.ProviderId == p.ProviderId && g.ContentType == "live" && g.Active && g.ChannelCount > 0
                && !db.ProfileGroupFilters.Any(f =>
                    f.ProfileId == profileId && f.ProviderGroupId == g.ProviderGroupId
                    && f.Decision == LineupReviewSemantics.GroupDecisionExclude)
                && !db.ProviderChannels.Any(c => c.ProviderGroupId == g.ProviderGroupId && c.Active)));

    public static async Task<Changes> ApplyAsync(
        ApplicationDbContext db,
        string providerId,
        IReadOnlyList<string>? profileIdsInput,
        CancellationToken cancellationToken)
    {
        var profileIds = (profileIdsInput ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .ToHashSet(StringComparer.Ordinal);

        var existing = await db.ProfileProviders
            .Where(x => x.ProviderId == providerId)
            .ToListAsync(cancellationToken);

        var removed = existing.Where(x => !profileIds.Contains(x.ProfileId)).ToList();
        db.ProfileProviders.RemoveRange(removed);

        var added = new List<string>();
        foreach (var link in existing.Where(x => !x.Enabled && profileIds.Contains(x.ProfileId)))
        {
            link.Enabled = true;
            added.Add(link.ProfileId);
        }

        profileIds.ExceptWith(existing.Select(x => x.ProfileId));
        foreach (var profileId in profileIds)
        {
            var last = await db.ProfileProviders
                .Where(x => x.ProfileId == profileId)
                .MaxAsync(x => (int?)x.Priority, cancellationToken);

            db.ProfileProviders.Add(new ProfileProvider
            {
                ProviderId = providerId,
                ProfileId = profileId,
                Priority = (last ?? 0) + 1,
                Enabled = true,
            });
        }

        added.AddRange(profileIds);
        return new Changes(added, removed.Select(x => x.ProfileId).ToList());
    }
}
