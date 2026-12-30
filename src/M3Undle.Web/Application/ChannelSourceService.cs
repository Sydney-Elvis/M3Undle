using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>
/// Reads and assigns the ordered sources of a published channel. Nothing here touches the channel's
/// stream key, number or guide ID, and a change applies the next time someone tunes, without a build.
/// </summary>
public sealed class ChannelSourceService(IServiceScopeFactory scopeFactory, ILogger<ChannelSourceService> logger)
{
    public const int MaxSources = 10;
    private const int MaxCandidates = 50;

    public async Task<List<PublishedChannelDto>> ListChannelsAsync(string profileId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.CanonicalChannels
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.OriginProviderChannelId != null)
            .OrderBy(x => x.ChannelNumber ?? int.MaxValue)
            .ThenBy(x => x.DisplayName)
            .Select(x => new PublishedChannelDto
            {
                ChannelId = x.ChannelId,
                DisplayName = x.DisplayName,
                ChannelNumber = x.ChannelNumber,
                GroupName = x.GroupName,
                BackupCount = x.ChannelSources.Count > 1 ? x.ChannelSources.Count - 1 : 0,
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<ChannelSourcesDto?> GetAsync(string profileId, string channelId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var channel = await db.CanonicalChannels
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId && x.ChannelId == channelId)
            .Select(x => new { x.DisplayName, x.OriginProviderChannelId })
            .SingleOrDefaultAsync(cancellationToken);
        if (channel is null)
            return null;

        var ids = await db.ChannelSources
            .AsNoTracking()
            .Where(x => x.ChannelId == channelId)
            .OrderBy(x => x.Priority)
            .Select(x => x.ProviderChannelId)
            .ToListAsync(cancellationToken);
        // Without rows the channel plays from the provider channel it was built from.
        if (ids.Count == 0 && channel.OriginProviderChannelId is { } origin)
            ids.Add(origin);

        var byId = await Describe(db, profileId, db.ProviderChannels.Where(x => ids.Contains(x.ProviderChannelId)))
            .ToDictionaryAsync(x => x.ProviderChannelId, cancellationToken);

        return new ChannelSourcesDto
        {
            ChannelId = channelId,
            DisplayName = channel.DisplayName,
            Sources = ids.Where(byId.ContainsKey).Select(x => byId[x]).ToList(),
        };
    }

    /// <summary>Live channels of this profile's providers whose name contains the search text.</summary>
    public async Task<List<ChannelSourceDto>> SearchCandidatesAsync(string profileId, string? search, CancellationToken cancellationToken)
    {
        var term = search?.Trim().ToUpperInvariant() ?? string.Empty;
        if (term.Length < 2)
            return [];

        var pattern = "%" + term.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%";
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var matches = db.ProviderChannels
            .Where(x => x.Active && x.ContentType == "live" && !x.IsPlaceholder
                        && x.Provider.Enabled
                        && x.Provider.ProfileProviders.Any(p => p.ProfileId == profileId && p.Enabled)
                        && EF.Functions.Like(x.DisplayName.ToUpper(), pattern, @"\"))
            .OrderBy(x => x.DisplayName.ToUpper())
            .ThenBy(x => x.ProviderChannelId)
            .Take(MaxCandidates);

        return (await Describe(db, profileId, matches).ToListAsync(cancellationToken))
            .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Replaces the ordered source list. Returns a message when the request is not acceptable.</summary>
    public async Task<(bool Found, string? Error)> SetAsync(
        string profileId, string channelId, IReadOnlyList<string> providerChannelIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var channel = await db.CanonicalChannels
            .Include(x => x.ChannelSources)
            .SingleOrDefaultAsync(x => x.ProfileId == profileId && x.ChannelId == channelId, cancellationToken);
        if (channel is null)
            return (false, null);

        if (providerChannelIds.Count == 0)
            return (true, "A channel needs at least one source.");
        if (providerChannelIds.Count > MaxSources)
            return (true, $"A channel can have at most {MaxSources} sources.");
        if (providerChannelIds.Distinct(StringComparer.Ordinal).Count() != providerChannelIds.Count)
            return (true, "The same source is listed twice.");

        // Sources already in use may be unavailable right now; keeping them is the point of assigning them.
        var kept = channel.ChannelSources.ToDictionary(x => x.ProviderChannelId, StringComparer.Ordinal);
        var added = await db.ProviderChannels
            .AsNoTracking()
            .Where(x => providerChannelIds.Contains(x.ProviderChannelId) && x.ContentType == "live"
                        && (x.ProviderChannelId == channel.OriginProviderChannelId
                            || (x.Active && x.Provider.ProfileProviders.Any(p => p.ProfileId == profileId && p.Enabled))))
            .ToDictionaryAsync(x => x.ProviderChannelId, x => x.ProviderId, cancellationToken);
        if (providerChannelIds.Any(x => !kept.ContainsKey(x) && !added.ContainsKey(x)))
            return (true, "A source must be a live channel from a provider linked to this profile.");

        // With only its own provider channel left there is nothing to store, and an old event channel
        // can be purged again.
        IReadOnlyList<string> stored = providerChannelIds is [var only] && only == channel.OriginProviderChannelId ? [] : providerChannelIds;

        var now = DateTime.UtcNow;
        db.ChannelSources.RemoveRange(kept.Values.Where(x => !stored.Contains(x.ProviderChannelId)));
        // Priorities are unique per channel, so the current ones move aside before the new order is written.
        foreach (var source in kept.Values.Where(x => stored.Contains(x.ProviderChannelId)))
            source.Priority = -source.Priority - 1;
        await db.SaveChangesAsync(cancellationToken);

        for (var i = 0; i < stored.Count; i++)
        {
            if (!kept.TryGetValue(stored[i], out var source))
            {
                source = new ChannelSource
                {
                    ChannelSourceId = Guid.NewGuid().ToString(),
                    ChannelId = channelId,
                    ProviderId = added[stored[i]],
                    ProviderChannelId = stored[i],
                    HealthState = "unknown",
                    CreatedUtc = now,
                };
                db.ChannelSources.Add(source);
            }

            source.Priority = i + 1;
            source.Enabled = true;
            source.UpdatedUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Channel {ChannelId} now has {SourceCount} source(s).", channelId, providerChannelIds.Count);
        return (true, null);
    }

    private static IQueryable<ChannelSourceDto> Describe(ApplicationDbContext db, string profileId, IQueryable<ProviderChannel> channels)
        => channels.AsNoTracking().Select(x => new ChannelSourceDto
        {
            ProviderChannelId = x.ProviderChannelId,
            DisplayName = x.DisplayName,
            GroupName = x.GroupTitle,
            ProviderId = x.ProviderId,
            ProviderName = x.Provider.Name,
            Available = x.Active && x.Provider.Enabled
                        && db.ProfileProviders.Any(p => p.ProfileId == profileId && p.ProviderId == x.ProviderId && p.Enabled),
        });
}
