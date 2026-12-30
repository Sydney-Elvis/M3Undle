using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>
/// Edits shared groups. Methods that can be refused return the reason, or null. Lineups change when
/// <see cref="PublishAsync"/> is called, so a series of edits needs one build.
/// </summary>
public sealed class SharedGroupService(IServiceScopeFactory scopeFactory, IRefreshTrigger refreshTrigger, AppEventBus eventBus)
{
    private const string GroupMissing = "This group no longer exists.";
    private const string ChannelMissing = "This channel is no longer in the group.";
    private const int MaxResults = 50;

    // -------------------------------------------------------------------------
    // Groups
    // -------------------------------------------------------------------------

    public async Task<List<SharedGroupDto>> ListAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await ListAsync(db, db.SharedGroups, cancellationToken);
    }

    private static async Task<List<SharedGroupDto>> ListAsync(
        ApplicationDbContext db, IQueryable<SharedGroup> groups, CancellationToken cancellationToken)
    {
        var result = await groups
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new SharedGroupDto
            {
                SharedGroupId = x.SharedGroupId,
                Name = x.Name,
                DisplayName = x.DisplayName,
                ChannelMode = x.ChannelMode,
                TrackingPolicy = x.TrackingPolicy,
                TrackingKeywords = x.TrackingKeywords,
                AutoNumStart = x.AutoNumStart,
                AutoNumEnd = x.AutoNumEnd,
                ChannelCount = x.Channels.Count(c => c.State == LineupReviewSemantics.ChannelStateIncluded),
                PendingCount = x.Channels.Count(c => c.State == LineupReviewSemantics.ChannelStatePending && c.ProviderChannel.Active),
            })
            .ToListAsync(cancellationToken);

        var uses = (await db.ProfileSharedGroups
            .AsNoTracking()
            .OrderBy(x => x.Profile.Name)
            .Select(x => new
            {
                x.SharedGroupId,
                Use = new SharedGroupUseDto
                {
                    ProfileId = x.ProfileId,
                    ProfileName = x.Profile.Name,
                    LeftOutCount = x.SharedGroup.Channels.Count(c =>
                        c.State == LineupReviewSemantics.ChannelStateIncluded
                        && !db.ProfileProviders.Any(p => p.ProfileId == x.ProfileId && p.Enabled
                            && (p.ProviderId == c.ProviderChannel.ProviderId || c.Sources.Any(s => s.ProviderChannel.ProviderId == p.ProviderId)))),
                },
            })
            .ToListAsync(cancellationToken))
            .ToLookup(x => x.SharedGroupId, x => x.Use, StringComparer.Ordinal);
        foreach (var group in result)
            group.Profiles = [.. uses[group.SharedGroupId]];

        return result;
    }

    public async Task<(SharedGroupDto? Group, string? Error)> CreateAsync(
        string name, string? displayName, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (await ValidateNamesAsync(db, name, displayName, exceptId: null, cancellationToken) is { } error)
            return (null, error);

        var group = NewGroup(Guid.NewGuid().ToString(), name, displayName, DateTime.UtcNow);
        db.SharedGroups.Add(group);
        await db.SaveChangesAsync(cancellationToken);
        return ((await ListAsync(db, db.SharedGroups.Where(x => x.SharedGroupId == group.SharedGroupId), cancellationToken)).Single(), null);
    }

    private static SharedGroup NewGroup(string id, string name, string? displayName, DateTime now) => new()
    {
        SharedGroupId = id,
        Name = name.Trim(),
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? name.Trim() : displayName.Trim(),
        ChannelMode = LineupReviewSemantics.GroupModeManualReview,
        TrackingPolicy = LineupReviewSemantics.TrackingPolicyReview,
        CreatedUtc = now,
        UpdatedUtc = now,
    };

    private static async Task<string?> ValidateNamesAsync(
        ApplicationDbContext db, string name, string? displayName, string? exceptId, CancellationToken cancellationToken)
    {
        foreach (var value in new[] { name, displayName ?? string.Empty })
        {
            if (value.Trim().Length > 200)
                return "Names must be 200 characters or fewer.";
            if (value.Any(char.IsControl))
                return "Names must not contain control characters.";
        }

        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return "Name is required.";

        return await db.SharedGroups.AnyAsync(x => x.Name == trimmed && x.SharedGroupId != exceptId, cancellationToken)
            ? $"There is already a shared group named \"{trimmed}\"."
            : null;
    }

    public async Task<string?> UpdateAsync(string groupId, UpdateSharedGroupRequest request, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var group = await db.SharedGroups.SingleOrDefaultAsync(x => x.SharedGroupId == groupId, cancellationToken);
        if (group is null)
            return GroupMissing;
        if (await ValidateNamesAsync(db, request.Name, request.DisplayName, groupId, cancellationToken) is { } error)
            return error;
        if (request.AutoNumStart is < 1 || request.AutoNumEnd is < 1)
            return "Channel numbers start at 1.";
        if (request.AutoNumEnd is not null && (request.AutoNumStart is null || request.AutoNumEnd < request.AutoNumStart))
            return "The last number must not be lower than the first.";

        group.Name = request.Name.Trim();
        group.DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? group.Name : request.DisplayName.Trim();
        group.ChannelMode = LineupReviewSemantics.NormalizeGroupMode(request.ChannelMode);
        group.TrackingPolicy = LineupReviewSemantics.NormalizeTrackingPolicy(request.TrackingPolicy);
        group.TrackingKeywords = NullIfBlank(request.TrackingKeywords);
        group.AutoNumStart = request.AutoNumStart;
        group.AutoNumEnd = request.AutoNumEnd;
        group.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        // Channels waiting for review may be wanted under the new settings.
        await SharedGroupMaintenance.SyncLinkedChannelsAsync(db, providerId: null, groupId, group.UpdatedUtc, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Copies the channels, settings, linked groups and backups. No profile uses the copy yet.</summary>
    public async Task<(string? GroupId, string? Error)> CopyAsync(string groupId, string name, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var source = await db.SharedGroups
            .AsNoTracking()
            .Include(x => x.Channels).ThenInclude(x => x.Sources)
            .Include(x => x.ProviderLinks)
            .AsSplitQuery()
            .SingleOrDefaultAsync(x => x.SharedGroupId == groupId, cancellationToken);
        if (source is null)
            return (null, GroupMissing);
        if (await ValidateNamesAsync(db, name, source.DisplayName, exceptId: null, cancellationToken) is { } error)
            return (null, error);

        var now = DateTime.UtcNow;
        var copy = NewGroup(Guid.NewGuid().ToString(), name, source.DisplayName, now);
        copy.ChannelMode = source.ChannelMode;
        copy.TrackingPolicy = source.TrackingPolicy;
        copy.TrackingKeywords = source.TrackingKeywords;
        copy.AutoNumStart = source.AutoNumStart;
        copy.AutoNumEnd = source.AutoNumEnd;
        copy.ProviderLinks = source.ProviderLinks
            .Select(x => new SharedGroupProviderLink { ProviderGroupId = x.ProviderGroupId, CreatedUtc = now })
            .ToList();
        copy.Channels = source.Channels.Select(x => new SharedGroupChannel
        {
            SharedGroupChannelId = Guid.NewGuid().ToString(),
            ProviderChannelId = x.ProviderChannelId,
            State = x.State,
            Position = x.Position,
            ChannelNumber = x.ChannelNumber,
            DisplayNameOverride = x.DisplayNameOverride,
            TvgIdOverride = x.TvgIdOverride,
            CreatedUtc = now,
            UpdatedUtc = now,
            Sources = x.Sources
                .Select(s => new SharedGroupChannelSource { ProviderChannelId = s.ProviderChannelId, Priority = s.Priority })
                .ToList(),
        }).ToList();
        db.SharedGroups.Add(copy);
        await db.SaveChangesAsync(cancellationToken);
        return (copy.SharedGroupId, null);
    }

    /// <summary>
    /// Deletes the group and rebuilds the profiles that used it. Refused, naming those profiles, unless
    /// <paramref name="evenIfUsed"/> is set.
    /// </summary>
    public async Task<string?> DeleteAsync(string groupId, bool evenIfUsed, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var users = await db.ProfileSharedGroups
            .Where(x => x.SharedGroupId == groupId)
            .OrderBy(x => x.Profile.Name)
            .Select(x => new { x.ProfileId, x.Profile.Name })
            .ToListAsync(cancellationToken);
        if (users.Count > 0 && !evenIfUsed)
            return $"This group is used by {string.Join(", ", users.Select(x => $"\"{x.Name}\""))}.";

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SharedGroupChannelSources.Where(x => x.Channel.SharedGroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await db.SharedGroupChannels.Where(x => x.SharedGroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await db.SharedGroupProviderLinks.Where(x => x.SharedGroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await db.ProfileSharedGroups.Where(x => x.SharedGroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        var deleted = await db.SharedGroups.Where(x => x.SharedGroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (deleted == 0)
            return GroupMissing;

        if (users.Count > 0)
            refreshTrigger.QueueProfileUpdate(users.Select(x => x.ProfileId).ToList());
        return null;
    }

    /// <summary>
    /// Updates the lineups of the profiles that use the group, and downloads a provider only when a linked
    /// group's channels were never stored. Returns the number of profiles.
    /// </summary>
    public async Task<int> PublishAsync(string groupId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var profileIds = await db.ProfileSharedGroups
            .Where(x => x.SharedGroupId == groupId && x.Profile.Enabled)
            .Select(x => x.ProfileId)
            .ToListAsync(cancellationToken);
        var toDownload = await db.SharedGroupProviderLinks
            .Where(x => x.SharedGroupId == groupId && x.ProviderGroup.Active && x.ProviderGroup.ChannelCount > 0
                        && x.ProviderGroup.Provider.Enabled
                        && !db.ProviderChannels.Any(c => c.ProviderGroupId == x.ProviderGroupId && c.Active))
            .Select(x => x.ProviderGroup.ProviderId)
            .Distinct()
            .ToListAsync(cancellationToken);

        if (profileIds.Count > 0 || toDownload.Count > 0)
            refreshTrigger.QueueProfileUpdate(profileIds, toDownload);
        return profileIds.Count;
    }

    // -------------------------------------------------------------------------
    // Channels
    // -------------------------------------------------------------------------

    /// <summary>The group's channels in the order viewers see them, then those waiting for review.</summary>
    public async Task<List<SharedGroupChannelDto>> ListChannelsAsync(string groupId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.SharedGroupChannels
            .AsNoTracking()
            .Where(x => x.SharedGroupId == groupId
                        && (x.State == LineupReviewSemantics.ChannelStateIncluded
                            || (x.State == LineupReviewSemantics.ChannelStatePending && x.ProviderChannel.Active)))
            .Select(x => new
            {
                x.Position,
                Channel = new SharedGroupChannelDto
                {
                    SharedGroupChannelId = x.SharedGroupChannelId,
                    ProviderChannelId = x.ProviderChannelId,
                    ProviderDisplayName = x.ProviderChannel.DisplayName,
                    DisplayNameOverride = x.DisplayNameOverride,
                    TvgIdOverride = x.TvgIdOverride,
                    ChannelNumber = x.ChannelNumber,
                    State = x.State,
                    GroupName = x.ProviderChannel.GroupTitle,
                    ProviderName = x.ProviderChannel.Provider.Name,
                    Available = x.ProviderChannel.Active && x.ProviderChannel.Provider.Enabled,
                },
            })
            .ToListAsync(cancellationToken);

        var sources = (await db.SharedGroupChannelSources
            .AsNoTracking()
            .Where(x => x.Channel.SharedGroupId == groupId)
            .OrderBy(x => x.Priority)
            .Select(x => new
            {
                x.SharedGroupChannelId,
                Source = new ChannelSourceDto
                {
                    ProviderChannelId = x.ProviderChannelId,
                    DisplayName = x.ProviderChannel.DisplayName,
                    GroupName = x.ProviderChannel.GroupTitle,
                    ProviderId = x.ProviderChannel.ProviderId,
                    ProviderName = x.ProviderChannel.Provider.Name,
                    Available = x.ProviderChannel.Active && x.ProviderChannel.Provider.Enabled,
                },
            })
            .ToListAsync(cancellationToken))
            .ToLookup(x => x.SharedGroupChannelId, x => x.Source, StringComparer.Ordinal);
        foreach (var row in rows)
            row.Channel.Sources = [.. sources[row.Channel.SharedGroupChannelId]];

        // The same order the build gives them.
        return rows
            .OrderBy(x => x.Channel.State == LineupReviewSemantics.ChannelStateIncluded ? 0 : 1)
            .ThenBy(x => x.Position ?? int.MaxValue)
            .ThenBy(x => x.Channel.ChannelNumber ?? int.MaxValue)
            .ThenBy(x => x.Channel.ProviderDisplayName, StringComparer.Ordinal)
            .Select(x => x.Channel)
            .ToList();
    }

    /// <summary>Live channels of every enabled provider whose name contains every word of the search.</summary>
    public async Task<List<ChannelSourceDto>> SearchChannelsAsync(string? search, string? providerId, CancellationToken cancellationToken)
    {
        var term = search?.Trim() ?? string.Empty;
        if (term.Length < ChannelNameSearch.MinLength)
            return [];

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        return await db.ProviderChannels
            .AsNoTracking()
            .Where(x => x.Active && x.ContentType == "live" && !x.IsPlaceholder && x.Provider.Enabled
                        && (providerId == null || x.ProviderId == providerId))
            .WhereNameMatches(term)
            .OrderBy(x => x.DisplayName.ToUpper())
            .ThenBy(x => x.ProviderChannelId)
            .Take(MaxResults)
            .Select(x => new ChannelSourceDto
            {
                ProviderChannelId = x.ProviderChannelId,
                DisplayName = x.DisplayName,
                GroupName = x.GroupTitle,
                ProviderId = x.ProviderId,
                ProviderName = x.Provider.Name,
                Available = true,
            })
            .ToListAsync(cancellationToken);
    }

    /// <summary>Adds provider channels, including ones waiting for review or removed earlier.</summary>
    public async Task<string?> AddChannelsAsync(string groupId, IReadOnlyList<string> providerChannelIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (!await db.SharedGroups.AnyAsync(x => x.SharedGroupId == groupId, cancellationToken))
            return GroupMissing;

        var ids = providerChannelIds.Distinct(StringComparer.Ordinal).ToList();
        var known = await db.ProviderChannels.CountAsync(x => ids.Contains(x.ProviderChannelId) && x.ContentType == "live", cancellationToken);
        if (known != ids.Count)
            return "Only live channels that a provider still has can be added.";

        var now = DateTime.UtcNow;
        var rows = await db.SharedGroupChannels
            .Where(x => x.SharedGroupId == groupId && ids.Contains(x.ProviderChannelId))
            .ToDictionaryAsync(x => x.ProviderChannelId, StringComparer.Ordinal, cancellationToken);
        foreach (var id in ids)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                row = new SharedGroupChannel
                {
                    SharedGroupChannelId = Guid.NewGuid().ToString(),
                    SharedGroupId = groupId,
                    ProviderChannelId = id,
                    CreatedUtc = now,
                };
                db.SharedGroupChannels.Add(row);
            }

            row.State = LineupReviewSemantics.ChannelStateIncluded;
            row.UpdatedUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Removes a channel. One a linked provider group offers is remembered, so it is not added back.</summary>
    public async Task<string?> RemoveChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.SharedGroupChannels
            .Include(x => x.Sources)
            .SingleOrDefaultAsync(x => x.SharedGroupChannelId == channelId, cancellationToken);
        if (row is null)
            return ChannelMissing;

        db.SharedGroupChannelSources.RemoveRange(row.Sources.ToList());
        if (await db.SharedGroupProviderLinks.AnyAsync(
                x => x.SharedGroupId == row.SharedGroupId
                     && db.ProviderChannels.Any(c => c.ProviderChannelId == row.ProviderChannelId && c.ProviderGroupId == x.ProviderGroupId),
                cancellationToken))
        {
            row.State = LineupReviewSemantics.ChannelStateExcluded;
            row.Position = null;
            row.ChannelNumber = null;
            row.DisplayNameOverride = null;
            row.TvgIdOverride = null;
            row.UpdatedUtc = DateTime.UtcNow;
        }
        else
        {
            db.SharedGroupChannels.Remove(row);
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<string?> UpdateChannelAsync(
        string channelId, UpdateSharedGroupChannelRequest request, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.SharedGroupChannels
            .Include(x => x.ProviderChannel)
            .SingleOrDefaultAsync(x => x.SharedGroupChannelId == channelId, cancellationToken);
        if (row is null)
            return ChannelMissing;
        if (request.ChannelNumber is < 1)
            return "Channel numbers start at 1.";
        if (request.ChannelNumber is int number)
        {
            var other = await db.SharedGroupChannels
                .Where(x => x.SharedGroupId == row.SharedGroupId && x.SharedGroupChannelId != channelId && x.ChannelNumber == number)
                .Select(x => x.DisplayNameOverride ?? x.ProviderChannel.DisplayName)
                .FirstOrDefaultAsync(cancellationToken);
            if (other is not null)
                return $"Number {number} is already used by \"{other}\" in this group.";
        }

        var name = NullIfBlank(request.DisplayName);
        row.ChannelNumber = request.ChannelNumber;
        row.DisplayNameOverride = name == row.ProviderChannel.DisplayName ? null : name;
        row.TvgIdOverride = NullIfBlank(request.TvgId);
        row.UpdatedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>
    /// Puts the group's channels in the given order; an empty list goes back to sorting by number and name.
    /// Channels that are not listed follow the listed ones. Numbers do not change.
    /// </summary>
    public async Task<string?> SetChannelOrderAsync(string groupId, IReadOnlyList<string> channelIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var rows = await db.SharedGroupChannels.Where(x => x.SharedGroupId == groupId).ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return GroupMissing;

        var places = channelIds.Distinct(StringComparer.Ordinal).Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        foreach (var row in rows)
            row.Position = places.TryGetValue(row.SharedGroupChannelId, out var place) ? place : null;
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Replaces what a channel plays from, in the order tried. Applies the next time someone tunes.</summary>
    public async Task<string?> SetSourcesAsync(string channelId, IReadOnlyList<string> providerChannelIds, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var row = await db.SharedGroupChannels
            .Include(x => x.Sources)
            .SingleOrDefaultAsync(x => x.SharedGroupChannelId == channelId, cancellationToken);
        if (row is null)
            return ChannelMissing;
        if (ChannelSourceService.CheckList(providerChannelIds) is { } error)
            return error;
        if (await db.ProviderChannels.CountAsync(
                x => providerChannelIds.Contains(x.ProviderChannelId) && x.ContentType == "live", cancellationToken) != providerChannelIds.Count)
            return "A source must be a live channel that a provider still has.";

        // Its own provider channel alone is what plays without a list.
        IReadOnlyList<string> stored = providerChannelIds is [var only] && only == row.ProviderChannelId ? [] : providerChannelIds;
        var kept = row.Sources.ToDictionary(x => x.ProviderChannelId, StringComparer.Ordinal);
        db.SharedGroupChannelSources.RemoveRange(kept.Values.Where(x => !stored.Contains(x.ProviderChannelId)));
        for (var i = 0; i < stored.Count; i++)
        {
            if (!kept.TryGetValue(stored[i], out var source))
            {
                source = new SharedGroupChannelSource { SharedGroupChannelId = channelId, ProviderChannelId = stored[i] };
                db.SharedGroupChannelSources.Add(source);
            }

            source.Priority = i + 1;
        }

        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    // -------------------------------------------------------------------------
    // Linked provider groups
    // -------------------------------------------------------------------------

    public async Task<List<SharedGroupLinkDto>> ListLinksAsync(string groupId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await Describe(db.SharedGroupProviderLinks.Where(x => x.SharedGroupId == groupId).Select(x => x.ProviderGroup))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Live groups of the enabled providers that are not linked to this group yet.</summary>
    public async Task<List<SharedGroupLinkDto>> SearchLinksAsync(string groupId, string? search, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var term = search?.Trim().ToUpperInvariant() ?? string.Empty;
        return await Describe(db.ProviderGroups.Where(x =>
                x.Active && x.ContentType == "live" && x.Provider.Enabled
                && x.RawName.ToUpper().Contains(term)
                && !db.SharedGroupProviderLinks.Any(l => l.SharedGroupId == groupId && l.ProviderGroupId == x.ProviderGroupId)))
            .Take(MaxResults)
            .ToListAsync(cancellationToken);
    }

    private static IQueryable<SharedGroupLinkDto> Describe(IQueryable<ProviderGroup> groups) => groups
        .AsNoTracking()
        .OrderBy(x => x.RawName)
        .ThenBy(x => x.Provider.Name)
        .Select(x => new SharedGroupLinkDto
        {
            ProviderGroupId = x.ProviderGroupId,
            Name = x.RawName,
            ProviderName = x.Provider.Name,
            ChannelCount = x.ChannelCount ?? 0,
        });

    public async Task<string?> AddLinkAsync(string groupId, string providerGroupId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (!await db.SharedGroups.AnyAsync(x => x.SharedGroupId == groupId, cancellationToken))
            return GroupMissing;
        if (!await db.ProviderGroups.AnyAsync(x => x.ProviderGroupId == providerGroupId && x.ContentType == "live", cancellationToken))
            return "This provider group no longer exists.";

        var now = DateTime.UtcNow;
        if (!await db.SharedGroupProviderLinks.AnyAsync(x => x.SharedGroupId == groupId && x.ProviderGroupId == providerGroupId, cancellationToken))
        {
            db.SharedGroupProviderLinks.Add(new SharedGroupProviderLink { SharedGroupId = groupId, ProviderGroupId = providerGroupId, CreatedUtc = now });
            await db.SaveChangesAsync(cancellationToken);
        }

        await SharedGroupMaintenance.SyncLinkedChannelsAsync(db, providerId: null, groupId, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    /// <summary>Unlinks a provider group. Channels already added stay; the ones waiting for review go.</summary>
    public async Task RemoveLinkAsync(string groupId, string providerGroupId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        await db.SharedGroupProviderLinks
            .Where(x => x.SharedGroupId == groupId && x.ProviderGroupId == providerGroupId)
            .ExecuteDeleteAsync(cancellationToken);
        await db.SharedGroupChannels
            .Where(x => x.SharedGroupId == groupId && x.State != LineupReviewSemantics.ChannelStateIncluded
                        && x.ProviderChannel.ProviderGroupId == providerGroupId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    // -------------------------------------------------------------------------
    // Groups in a profile
    // -------------------------------------------------------------------------

    public async Task<ProfileGroupsDto> GetProfileGroupsAsync(string profileId, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var used = await db.ProfileSharedGroups
            .AsNoTracking()
            .Where(x => x.ProfileId == profileId)
            .OrderBy(x => x.Position)
            .Select(x => new { x.SharedGroupId, x.CreatedUtc })
            .ToListAsync(cancellationToken);
        var linked = db.ProfileProviders.Where(x => x.ProfileId == profileId && x.Enabled).Select(x => x.ProviderId);
        var choices = await db.SharedGroups
            .AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new SharedGroupChoiceDto
            {
                SharedGroupId = x.SharedGroupId,
                Name = x.Name,
                DisplayName = x.DisplayName,
                ChannelCount = x.Channels.Count(c => c.State == LineupReviewSemantics.ChannelStateIncluded
                    && (linked.Contains(c.ProviderChannel.ProviderId) || c.Sources.Any(s => linked.Contains(s.ProviderChannel.ProviderId)))),
                LeftOutCount = x.Channels.Count(c => c.State == LineupReviewSemantics.ChannelStateIncluded
                    && !(linked.Contains(c.ProviderChannel.ProviderId) || c.Sources.Any(s => linked.Contains(s.ProviderChannel.ProviderId)))),
            })
            .ToListAsync(cancellationToken);
        var numbers = (await db.SharedGroupChannels
            .AsNoTracking()
            .Where(x => x.State == LineupReviewSemantics.ChannelStateIncluded && x.ChannelNumber != null
                        && (linked.Contains(x.ProviderChannel.ProviderId) || x.Sources.Any(s => linked.Contains(s.ProviderChannel.ProviderId))))
            .Select(x => new { x.SharedGroupId, Number = x.ChannelNumber!.Value, Name = x.DisplayNameOverride ?? x.ProviderChannel.DisplayName })
            .ToListAsync(cancellationToken))
            .ToLookup(x => x.SharedGroupId, StringComparer.Ordinal);
        foreach (var choice in choices)
            choice.Numbers = numbers[choice.SharedGroupId].GroupBy(x => x.Number).ToDictionary(x => x.Key, x => x.First().Name);

        var lineup = await BuildLineupAsync(db, profileId, cancellationToken);
        var shared = choices.ToDictionary(x => x.SharedGroupId, StringComparer.Ordinal);
        var own = lineup
            .Where(x => PublishedChannelIdentity.CustomGroupIdOf(x.PlacementKey) is not { } id || !shared.ContainsKey(id))
            .ToList();
        var ownCounts = own.CountBy(x => x.GroupTitle ?? string.Empty).ToDictionary(StringComparer.Ordinal);

        var result = new ProfileGroupsDto
        {
            SharedGroups = choices,
            UsedSince = used.OrderBy(x => x.CreatedUtc).Select(x => x.SharedGroupId).ToList(),
            OwnNumbers = own.Where(x => x.TvgChno.HasValue).GroupBy(x => x.TvgChno!.Value).ToDictionary(x => x.Key, x => x.First().DisplayName),
        };
        var remaining = used.Select(x => shared[x.SharedGroupId]).ToList();
        foreach (var title in lineup.Select(x => x.GroupTitle ?? string.Empty).Distinct(StringComparer.Ordinal))
        {
            if (ownCounts.TryGetValue(title, out var count))
                result.Groups.Add(new ProfileGroupDto(title, null) { ChannelCount = count });
            result.Groups.AddRange(remaining.Where(x => x.DisplayName == title).Select(ToGroup));
            remaining.RemoveAll(x => x.DisplayName == title);
        }

        result.Groups.AddRange(remaining.Select(ToGroup));
        return result;

        static ProfileGroupDto ToGroup(SharedGroupChoiceDto x) => new(x.DisplayName, x.SharedGroupId) { ChannelCount = x.ChannelCount };
    }

    private static async Task<List<ChannelIndexEntry>> BuildLineupAsync(
        ApplicationDbContext db, string profileId, CancellationToken cancellationToken)
    {
        var links = await db.ProfileProviders
            .AsNoTracking()
            .Include(x => x.Provider)
            .Where(x => x.ProfileId == profileId && x.Enabled && x.Provider.Enabled)
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return [];

        return SnapshotBuilder.BuildLineup(await SnapshotBuilder.LoadLiveBuildInputsAsync(
            db,
            profileId,
            SnapshotBuilder.InLineupOrder(links)
                .Select(x => new SnapshotBuilder.LineupProvider(x.ProviderId, IncludeVod: false, IncludeSeries: false, []))
                .ToList(),
            cancellationToken), profileId);
    }

    /// <summary>
    /// Numbers set on more than one channel once a profile uses these shared groups, described for the user.
    /// The profile's own mapping keeps a number first, then the shared group that joined the profile first.
    /// </summary>
    public static List<string> FindNumberClashes(ProfileGroupsDto profile, IEnumerable<string> sharedGroupIds)
    {
        var holders = profile.OwnNumbers.ToDictionary(x => x.Key, x => $"\"{x.Value}\" in this profile's mapping");
        var clashes = new SortedDictionary<int, string>();
        foreach (var group in sharedGroupIds.Select(id => profile.SharedGroups.FirstOrDefault(x => x.SharedGroupId == id)).OfType<SharedGroupChoiceDto>())
        {
            foreach (var (number, name) in group.Numbers)
            {
                var channel = $"\"{name}\" in {group.Name}";
                if (!holders.TryAdd(number, channel) && holders[number] != channel)
                    clashes.TryAdd(number, $"{number}: {holders[number]} and {channel}");
            }
        }

        return [.. clashes.Values];
    }

    /// <summary>Sets which shared groups a profile uses and the order of all its groups, then updates its lineup.</summary>
    public async Task<string?> SetProfileGroupsAsync(string profileId, IReadOnlyList<ProfileGroupDto> groups, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (!await db.Profiles.AnyAsync(x => x.ProfileId == profileId, cancellationToken))
            return "This profile no longer exists.";
        var ids = groups.Select(x => x.SharedGroupId).OfType<string>().ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
            return "The same shared group is listed twice.";
        if (await db.SharedGroups.CountAsync(x => ids.Contains(x.SharedGroupId), cancellationToken) != ids.Count)
            return "One of these shared groups no longer exists.";

        await ApplyProfileGroupsAsync(db, profileId, groups, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        refreshTrigger.QueueProfileUpdate([profileId]);
        return null;
    }

    private static async Task ApplyProfileGroupsAsync(
        ApplicationDbContext db, string profileId, IReadOnlyList<ProfileGroupDto> groups, CancellationToken cancellationToken)
    {
        var titles = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].SharedGroupId is null)
                titles.TryAdd(groups[i].DisplayName, i);
        }

        foreach (var filter in await db.ProfileGroupFilters.Include(x => x.ProviderGroup).Where(x => x.ProfileId == profileId).ToListAsync(cancellationToken))
            filter.Position = titles.TryGetValue(filter.OutputName ?? filter.ProviderGroup.RawName, out var place) ? place : null;
        foreach (var custom in await db.ProfileCustomGroups.Where(x => x.ProfileId == profileId).ToListAsync(cancellationToken))
            custom.Position = titles.TryGetValue(custom.Name, out var place) ? place : null;

        var used = await db.ProfileSharedGroups
            .Where(x => x.ProfileId == profileId)
            .ToDictionaryAsync(x => x.SharedGroupId, StringComparer.Ordinal, cancellationToken);
        var now = DateTime.UtcNow;
        for (var i = 0; i < groups.Count; i++)
        {
            if (groups[i].SharedGroupId is not { } id)
                continue;

            if (!used.Remove(id, out var use))
            {
                // Distinct times keep the order in which they joined.
                use = new ProfileSharedGroup { ProfileId = profileId, SharedGroupId = id, CreatedUtc = now.AddTicks(i) };
                db.ProfileSharedGroups.Add(use);
            }

            use.Position = i;
        }

        db.ProfileSharedGroups.RemoveRange(used.Values);
    }

    // -------------------------------------------------------------------------
    // Saving a profile's group as a shared one
    // -------------------------------------------------------------------------

    /// <summary>
    /// Makes a shared group from a custom or mapped group of a profile, with its numbers, names and backups.
    /// When it replaces the original, the profile's channels keep their numbers and stream keys.
    /// </summary>
    public async Task<(string? GroupId, string? Error)> SaveAsSharedAsync(
        string profileId, SaveAsSharedGroupRequest request, CancellationToken cancellationToken)
    {
        if (request.Replace && refreshTrigger.IsRefreshing)
            return (null, "A refresh or build is running. Try again when it has finished.");

        // Read before anything changes, so the new group can take the original's place.
        var order = request.Replace ? (await GetProfileGroupsAsync(profileId, cancellationToken)).Groups : [];

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        if (await ValidateNamesAsync(db, request.Name, displayName: null, exceptId: null, cancellationToken) is { } error)
            return (null, error);

        var now = DateTime.UtcNow;
        var lineup = await BuildLineupAsync(db, profileId, cancellationToken);
        string title, placement;
        SharedGroup group;

        if (request.CustomGroupId is { } customGroupId)
        {
            var custom = await db.ProfileCustomGroups
                .Include(x => x.Channels)
                .Include(x => x.ProviderLinks)
                .AsSplitQuery()
                .SingleOrDefaultAsync(x => x.CustomGroupId == customGroupId && x.ProfileId == profileId, cancellationToken);
            if (custom is null)
                return (null, GroupMissing);

            title = custom.Name;
            placement = PublishedChannelIdentity.CustomGroupPlacement(customGroupId);
            // With the same ID, what the profile has published stays in place.
            group = NewGroup(request.Replace ? customGroupId : Guid.NewGuid().ToString(), request.Name, title, now);
            group.ChannelMode = LineupReviewSemantics.NormalizeGroupMode(custom.ChannelMode);
            group.TrackingPolicy = LineupReviewSemantics.NormalizeTrackingPolicy(custom.TrackingPolicy);
            group.TrackingKeywords = custom.TrackingKeywords;
            group.AutoNumStart = custom.AutoNumStart;
            group.AutoNumEnd = custom.AutoNumEnd;
            group.ProviderLinks = custom.ProviderLinks
                .Select(x => new SharedGroupProviderLink { ProviderGroupId = x.ProviderGroupId, CreatedUtc = now })
                .ToList();
            group.Channels = custom.Channels
                .Select(x => NewChannel(x.ProviderChannelId, x.State, x.ChannelNumber, x.DisplayNameOverride, x.TvgIdOverride))
                .ToList();

            if (request.Replace)
            {
                db.ProfileCustomGroupChannels.RemoveRange(custom.Channels.ToList());
                db.ProfileCustomGroupProviderLinks.RemoveRange(custom.ProviderLinks.ToList());
                db.ProfileCustomGroups.Remove(custom);
            }
        }
        else
        {
            title = request.GroupName ?? string.Empty;
            placement = PublishedChannelIdentity.LineupPlacement;
            var filters = await db.ProfileGroupFilters
                .Include(x => x.ChannelFilters)
                .Where(x => x.ProfileId == profileId && x.Decision == LineupReviewSemantics.GroupDecisionInclude
                            && (x.OutputName ?? x.ProviderGroup.RawName) == title
                            && x.ProviderGroup.ContentType != "vod" && x.ProviderGroup.ContentType != "series")
                .ToListAsync(cancellationToken);
            if (filters.Count == 0)
                return (null, GroupMissing);

            var rows = filters.SelectMany(x => x.ChannelFilters).ToList();
            if (request.Replace && rows.Any(x => x.OutputGroupName is not null && x.OutputGroupName != title
                                                 && x.State == LineupReviewSemantics.ChannelStateIncluded))
                return (null, "Some of this group's channels are shown under another group name, so it can't be replaced. Save it without replacing.");

            var automatic = filters.FirstOrDefault(x => LineupReviewSemantics.NormalizeGroupMode(x.ChannelMode) == LineupReviewSemantics.GroupModeAutoUpdate);
            group = NewGroup(Guid.NewGuid().ToString(), request.Name, title, now);
            group.AutoNumStart = filters.Min(x => x.AutoNumStart);
            group.AutoNumEnd = filters.OrderBy(x => x.AutoNumStart ?? int.MaxValue).First().AutoNumEnd;
            if (automatic is not null)
            {
                group.ChannelMode = LineupReviewSemantics.GroupModeAutoUpdate;
                group.TrackingPolicy = LineupReviewSemantics.NormalizeTrackingPolicy(automatic.TrackingPolicy);
                group.TrackingKeywords = automatic.TrackingKeywords;
                group.ProviderLinks = filters
                    .Where(x => LineupReviewSemantics.NormalizeGroupMode(x.ChannelMode) == LineupReviewSemantics.GroupModeAutoUpdate)
                    .Select(x => new SharedGroupProviderLink { ProviderGroupId = x.ProviderGroupId, CreatedUtc = now })
                    .ToList();
            }

            var overrides = rows.GroupBy(x => x.ProviderChannelId).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            var listed = lineup
                .Where(x => x.PlacementKey == placement && x.GroupTitle == title)
                .DistinctBy(x => x.ProviderChannelId)
                .ToDictionary(x => x.ProviderChannelId, StringComparer.Ordinal);
            var listedIds = listed.Keys.ToList();
            var events = await db.ProviderChannels
                .Where(x => listedIds.Contains(x.ProviderChannelId))
                .ToDictionaryAsync(x => x.ProviderChannelId, x => x.IsEvent, StringComparer.Ordinal, cancellationToken);

            // Current numbers become fixed, or sorting two providers' channels together would move them.
            // Event channels come and go, so theirs stay automatic.
            group.Channels = listed.Values
                .Where(x => events.ContainsKey(x.ProviderChannelId))
                .Select(x =>
                {
                    var row = overrides.GetValueOrDefault(x.ProviderChannelId);
                    return NewChannel(
                        x.ProviderChannelId, LineupReviewSemantics.ChannelStateIncluded,
                        events[x.ProviderChannelId] ? row?.ChannelNumber : x.TvgChno, row?.DisplayNameOverride, row?.TvgIdOverride);
                })
                .ToList();
            if (automatic is not null)
            {
                group.Channels = [.. group.Channels, .. rows
                    .Where(x => x.State == LineupReviewSemantics.ChannelStateExcluded && !listed.ContainsKey(x.ProviderChannelId))
                    .Select(x => x.ProviderChannelId)
                    .Distinct(StringComparer.Ordinal)
                    .Select(x => NewChannel(x, LineupReviewSemantics.ChannelStateExcluded, null, null, null))];
            }

            if (request.Replace)
            {
                foreach (var filter in filters)
                {
                    filter.Decision = LineupReviewSemantics.GroupDecisionExclude;
                    filter.Position = null;
                    filter.UpdatedUtc = now;
                }
            }
        }

        if (group.Channels.Count == 0 && group.ProviderLinks.Count == 0)
            return (null, "This group has no channels in the lineup yet. Choose some first.");

        // Backups belong to the group from now on.
        var published = await db.CanonicalChannels
            .Include(x => x.ChannelSources)
            .Where(x => x.ProfileId == profileId && x.PlacementKey == placement && x.OriginProviderChannelId != null)
            .ToDictionaryAsync(x => x.OriginProviderChannelId!, StringComparer.Ordinal, cancellationToken);
        foreach (var channel in group.Channels)
        {
            if (!published.TryGetValue(channel.ProviderChannelId, out var row))
                continue;

            var priority = 1;
            channel.Sources = row.ChannelSources
                .Where(x => x.Enabled)
                .OrderBy(x => x.Priority)
                .Select(x => new SharedGroupChannelSource { ProviderChannelId = x.ProviderChannelId, Priority = priority++ })
                .ToList();
            if (request.Replace)
            {
                row.PlacementKey = PublishedChannelIdentity.CustomGroupPlacement(group.SharedGroupId);
                db.ChannelSources.RemoveRange(row.ChannelSources.ToList());
            }
        }

        db.SharedGroups.Add(group);
        await db.SaveChangesAsync(cancellationToken);

        if (request.Replace)
        {
            var place = order.FindIndex(x => x.SharedGroupId is null && x.DisplayName == title);
            var replacement = new ProfileGroupDto(title, group.SharedGroupId);
            // A name that more than this group is listed under stays in the list.
            var onlyUse = lineup.Where(x => x.GroupTitle == title).All(x => x.PlacementKey == placement);
            if (place < 0)
                order.Add(replacement);
            else if (onlyUse)
                order[place] = replacement;
            else
                order.Insert(place + 1, replacement);

            await ApplyProfileGroupsAsync(db, profileId, order, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        if (request.Replace)
        {
            eventBus.Publish(AppEventKind.GroupFiltersChanged);
            refreshTrigger.QueueProfileUpdate([profileId]);
        }

        return (group.SharedGroupId, null);

        SharedGroupChannel NewChannel(string providerChannelId, string state, int? number, string? name, string? tvgId) => new()
        {
            SharedGroupChannelId = Guid.NewGuid().ToString(),
            ProviderChannelId = providerChannelId,
            State = LineupReviewSemantics.NormalizeChannelState(state),
            ChannelNumber = number,
            DisplayNameOverride = name,
            TvgIdOverride = tvgId,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
