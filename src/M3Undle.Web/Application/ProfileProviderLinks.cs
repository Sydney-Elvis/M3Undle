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
    public static async Task ApplyAsync(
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

        db.ProfileProviders.RemoveRange(existing.Where(x => !profileIds.Contains(x.ProfileId)));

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
    }
}
