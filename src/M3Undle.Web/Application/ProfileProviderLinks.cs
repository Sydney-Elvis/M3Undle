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
    /// <summary>Which bindings a call to <see cref="ApplyAsync"/> changed.</summary>
    public readonly record struct Changes(bool Added, bool Removed);

    /// <summary>
    /// The order of one profile's providers. Older installs often have equal priorities, so ties need a
    /// fixed rule. The links must be loaded with their provider.
    /// </summary>
    public static IEnumerable<ProfileProvider> InOrder(IEnumerable<ProfileProvider> links) =>
        links.OrderBy(x => x.Priority)
            .ThenBy(x => x.Provider.CreatedUtc)
            .ThenBy(x => x.ProviderId, StringComparer.Ordinal);

    /// <summary>
    /// Brings published lineups in line with an edited provider. Newly linked or enabled providers need a
    /// fetch, because group choices are set up while syncing; a provider that leaves only needs a build.
    /// </summary>
    public static void QueueUpdate(IRefreshTrigger trigger, bool wasEnabled, bool isEnabled, Changes links = default)
    {
        if (isEnabled && (!wasEnabled || links.Added))
            trigger.QueueRefresh();
        else if (wasEnabled && (!isEnabled || links.Removed))
            trigger.QueueBuild();
    }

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

        foreach (var link in existing.Where(x => profileIds.Contains(x.ProfileId)))
            link.Enabled = true;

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

        return new Changes(Added: profileIds.Count > 0, Removed: removed.Count > 0);
    }
}
