using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using M3Undle.Web.Streaming.Resolution;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static M3Undle.Web.Tests.Snapshots.CombinedLineupTests;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class SharedGroupTests
{
    [TestMethod]
    public async Task TwoGroupsWithOneDisplayName_GiveEachProfileItsOwnChannels()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddProfileAsync("guest", "provider-a", "provider-b");
        var news1 = await test.AddGroupAsync("news1", "News", "Alpha", "Bravo");
        var news2 = await test.AddGroupAsync("news2", "News", "Charlie");
        await test.UseAsync("profile-1", news1);
        await test.UseAsync("guest", news2);

        var main = await test.BuildAsync();
        var guest = await test.ReadLineupAsync("guest");

        CollectionAssert.AreEqual(new[] { ("News", "Alpha"), ("News", "Bravo") }, main.Select(x => (x.GroupTitle, x.DisplayName)).ToArray());
        CollectionAssert.AreEqual(new[] { ("News", "Charlie") }, guest.Select(x => (x.GroupTitle, x.DisplayName)).ToArray());
    }

    [TestMethod]
    public async Task ChangingAGroup_ReachesEveryProfileUsingIt_AndOnlyThose()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddProfileAsync("kids", "provider-a");
        await test.AddProfileAsync("other", "provider-a");
        var group = await test.AddGroupAsync("news", null, "Alpha");
        await test.UseAsync("profile-1", group);
        await test.UseAsync("kids", group);
        var before = await test.BuildAsync();

        await test.AddChannelsAsync(group, "Charlie");
        test.Trigger.Updated.Clear();
        Assert.AreEqual(2, await test.Service.PublishAsync(group, default));
        CollectionAssert.AreEquivalent(new[] { "profile-1", "kids" }, test.Trigger.Updated);

        var after = await test.BuildAsync();
        CollectionAssert.AreEqual(new[] { "Alpha", "Charlie" }, after.Select(x => x.DisplayName).ToArray());
        CollectionAssert.AreEqual(new[] { "Alpha", "Charlie" }, (await test.ReadLineupAsync("kids")).Select(x => x.DisplayName).ToArray());
        Assert.AreEqual(before[0].StreamKey, after[0].StreamKey);
    }

    [TestMethod]
    public async Task UsingASharedGroup_DoesNotMoveTheProfilesOwnNumbersOrKeys()
    {
        await using var test = await Setup.CreateAsync();
        await test.Lineup.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        var own = await test.BuildAsync();

        var group = await test.AddGroupAsync("extra", null, "Bravo", "Charlie");
        await test.SetNumberAsync(group, "Bravo", 100);
        await test.SetNumberAsync(group, "Charlie", 7);
        await test.UseAsync("profile-1", group);
        var combined = await test.BuildAsync();

        CollectionAssert.AreEqual(
            own.Select(x => (x.StreamKey, x.TvgChno)).ToArray(),
            combined.Where(x => x.GroupTitle == "Sports").Select(x => (x.StreamKey, x.TvgChno)).ToArray());
        Assert.AreEqual(7, combined.Single(x => x is { GroupTitle: "extra", DisplayName: "Charlie" }).TvgChno);
        var numbers = combined.Select(x => x.TvgChno).ToList();
        CollectionAssert.AllItemsAreUnique(numbers);

        CollectionAssert.AreEqual(
            new[] { "100: \"Alpha\" in this profile's mapping and \"Bravo\" in extra" },
            SharedGroupService.FindNumberClashes(await test.Service.GetProfileGroupsAsync("profile-1", default), [group]));
    }

    [TestMethod]
    public async Task Reordering_IsPublished_AndChangesNoNumberOrKey()
    {
        await using var test = await Setup.CreateAsync();
        await test.Lineup.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        var group = await test.AddGroupAsync("extra", null, "Alpha", "Bravo", "Charlie");
        await test.Service.UpdateAsync(group, new UpdateSharedGroupRequest { Name = "extra", AutoNumStart = 200 }, default);
        await test.UseAsync("profile-1", group);
        var before = await test.BuildAsync();
        CollectionAssert.AreEqual(new[] { "Sports", "extra" }, before.Select(x => x.GroupTitle).Distinct().ToArray());

        var groups = (await test.Service.GetProfileGroupsAsync("profile-1", default)).Groups;
        groups.Reverse();
        Assert.IsNull(await test.Service.SetProfileGroupsAsync("profile-1", groups, default));
        var channels = await test.Service.ListChannelsAsync(group, default);
        Assert.IsNull(await test.Service.SetChannelOrderAsync(group, channels.Select(x => x.SharedGroupChannelId).Reverse().ToList(), default));
        var after = await test.BuildAsync();

        CollectionAssert.AreEqual(
            new[] { "extra/Charlie", "extra/Bravo", "extra/Alpha", "Sports/Alpha", "Sports/Charlie" },
            after.Select(x => $"{x.GroupTitle}/{x.DisplayName}").ToArray());
        CollectionAssert.AreEquivalent(
            before.Select(x => (x.StreamKey, x.TvgChno, x.DisplayName)).ToArray(),
            after.Select(x => (x.StreamKey, x.TvgChno, x.DisplayName)).ToArray());
        CollectionAssert.AreEqual(groups, (await test.Service.GetProfileGroupsAsync("profile-1", default)).Groups);

        CollectionAssert.AreEqual(after.Select(x => x.StreamKey).ToArray(), (await PlaylistKeysAsync()).ToArray());

        async Task<List<string>> PlaylistKeysAsync()
        {
            await using var db = test.Lineup.Fixture.CreateDbContext();
            var lineup = await new ActiveSnapshotLineupRenderer(db).TryRenderActiveLineupAsync("profile-1", default);
            var context = new DefaultHttpContext();
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("m3undle.example.invalid");
            context.Response.Body = new MemoryStream();
            await new M3uSerializer().WriteAsync(context, lineup!, null, default);
            return System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray())
                .Split('\n').Where(x => x.StartsWith("http")).Select(x => new Uri(x).Segments[2].Trim('/')).ToList();
        }
    }

    [TestMethod]
    public async Task Reordering_DoesNotMoveTheNumbersHdHomeRunGivesUnnumberedChannels()
    {
        await using var test = await Setup.CreateAsync();
        var first = await test.AddGroupAsync("one", null, "Alpha", "Charlie");
        var second = await test.AddGroupAsync("two", null, "Bravo");
        await test.UseAsync("profile-1", first);
        await test.UseAsync("profile-1", second);
        var before = await NumbersAsync();

        var groups = (await test.Service.GetProfileGroupsAsync("profile-1", default)).Groups;
        groups.Reverse();
        await test.Service.SetProfileGroupsAsync("profile-1", groups, default);

        CollectionAssert.AreEqual(before, await NumbersAsync());

        async Task<List<string?>> NumbersAsync()
        {
            var entries = await test.BuildAsync();
            await using var db = test.Lineup.Fixture.CreateDbContext();
            var lineup = await new ActiveSnapshotLineupRenderer(db).TryRenderActiveLineupAsync("profile-1", default);
            var service = new HdHomeRunLineupService();
            return Enumerable.Range(1000, 3)
                .Select(n => entries.Single(e => e.StreamKey == service.TryResolveStreamKeyByGuideNumber(lineup!, n.ToString(), default)).DisplayName)
                .ToList<string?>();
        }
    }

    [TestMethod]
    public async Task ProfileWithOneProvider_NeverShowsOrPlaysAnothers()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddProfileAsync("kids", "provider-b");
        var group = await test.AddGroupAsync("news", null, "Alpha", "Bravo", "Charlie");
        await test.SetSourcesAsync(group, "Bravo", "Alpha", "Bravo");
        await test.UseAsync("kids", group);

        var kids = await test.BuildAsync("kids");

        Assert.AreEqual("Bravo", kids.Single().DisplayName);
        StringAssert.Contains(kids.Single().StreamUrl, "b.example.invalid");
        var resolved = await test.ResolveAsync("kids", kids.Single().StreamKey);
        Assert.AreEqual("provider-b", resolved.SourceDescriptor!.ProviderId);
        Assert.IsTrue(resolved.Candidates!.All(x => x.ProviderId == "provider-b"));
        Assert.AreEqual(2, (await test.Service.ListAsync(default)).Single().Profiles.Single().LeftOutCount);
    }

    [TestMethod]
    public async Task ChannelWithABackupFromAnotherProvider_PlaysThatInAProfileWithoutItsOwn()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddProfileAsync("kids", "provider-b");
        var group = await test.AddGroupAsync("news", null, "Alpha");
        await test.SetSourcesAsync(group, "Alpha", "Alpha", "Bravo");
        await test.UseAsync("profile-1", group);
        await test.UseAsync("kids", group);

        var main = (await test.BuildAsync()).Single();
        var kids = (await test.ReadLineupAsync("kids")).Single();

        CollectionAssert.AreEqual(
            new[] { "provider-a", "provider-b" },
            (await test.ResolveAsync("profile-1", main.StreamKey)).Candidates!.Select(x => x.ProviderId).ToArray());
        Assert.AreEqual("Bravo", kids.DisplayName, "It shows what it plays.");
        Assert.AreEqual("provider-b", (await test.ResolveAsync("kids", kids.StreamKey)).SourceDescriptor!.ProviderId);
    }

    [TestMethod]
    public async Task BackupOrder_AppliesWithoutABuild()
    {
        await using var test = await Setup.CreateAsync();
        var group = await test.AddGroupAsync("news", null, "Alpha");
        await test.UseAsync("profile-1", group);
        var channel = (await test.BuildAsync()).Single();
        Assert.IsNull((await test.ResolveAsync("profile-1", channel.StreamKey)).Candidates);

        await test.SetSourcesAsync(group, "Alpha", "Bravo", "Alpha");

        CollectionAssert.AreEqual(
            new[] { "provider-b", "provider-a" },
            (await test.ResolveAsync("profile-1", channel.StreamKey)).Candidates!.Select(x => x.ProviderId).ToArray());
    }

    [TestMethod]
    [DataRow(false, DisplayName = "disabled")]
    [DataRow(true, DisplayName = "deleted")]
    public async Task PrimaryProviderGone_ChannelKeepsNameNumberAndKey_AndPlaysTheBackup(bool delete)
    {
        await using var test = await Setup.CreateAsync();
        var group = await test.AddGroupAsync("news", null, "Alpha", "Charlie");
        await test.SetNumberAsync(group, "Alpha", 5);
        await test.SetSourcesAsync(group, "Alpha", "Alpha", "Bravo");
        await test.UseAsync("profile-1", group);
        var before = (await test.BuildAsync()).Single(x => x.DisplayName == "Alpha");

        if (delete)
        {
            await using var db = test.Lineup.Fixture.CreateDbContext();
            await SharedGroupMaintenance.ReleaseProviderAsync(db, "provider-a", default);
            await db.ProviderChannels.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
            await db.ProviderGroups.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
            await db.ProfileProviders.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
        }
        else
        {
            await test.Lineup.SetProviderEnabledAsync("provider-a", false);
        }

        var after = (await test.BuildAsync()).Single();

        Assert.AreEqual((before.StreamKey, before.DisplayName, before.TvgChno, before.GroupTitle), (after.StreamKey, after.DisplayName, after.TvgChno, after.GroupTitle));
        Assert.AreEqual("provider-b", after.ProviderId);
        Assert.AreEqual("provider-b", (await test.ResolveAsync("profile-1", after.StreamKey)).SourceDescriptor!.ProviderId);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "mapped group")]
    [DataRow(true, DisplayName = "custom group")]
    public async Task SaveAsShared_InPlaceOfTheOriginal_PublishesTheSameLineup(bool custom)
    {
        await using var test = await Setup.CreateAsync();
        await test.Lineup.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        await test.Lineup.IncludeGroupsAsync("provider-b", autoNumberFrom: 200);
        await using (var db = test.Lineup.Fixture.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            db.ProfileCustomGroups.Add(new ProfileCustomGroup { CustomGroupId = "custom-1", ProfileId = "profile-1", Name = "Mine", CreatedUtc = now, UpdatedUtc = now });
            foreach (var (name, number) in new[] { ("Bravo", 31), ("Alpha", 30) })
            {
                db.ProfileCustomGroupChannels.Add(new ProfileCustomGroupChannel
                {
                    CustomGroupChannelId = name, CustomGroupId = "custom-1", ProviderChannelId = await test.IdAsync(name),
                    ChannelNumber = number, DisplayNameOverride = name + " HD", CreatedUtc = now, UpdatedUtc = now,
                });
            }

            await db.SaveChangesAsync();
        }

        var title = custom ? "Mine" : "Sports";
        var before = await test.BuildAsync();
        await test.Lineup.AssignBackupAsync(
            before.Single(x => x.GroupTitle == title && x.DisplayName.StartsWith("Alpha")).ChannelId!, "Alpha", "Bravo");

        var (id, error) = await test.Service.SaveAsSharedAsync("profile-1", new SaveAsSharedGroupRequest
        {
            CustomGroupId = custom ? "custom-1" : null, GroupName = title, Name = "shared-1", Replace = true,
        }, default);
        Assert.IsNull(error);
        var after = await test.BuildAsync();

        CollectionAssert.AreEqual(
            before.Select(x => (x.StreamKey, x.DisplayName, x.TvgChno, x.GroupTitle, x.ChannelId)).ToArray(),
            after.Select(x => (x.StreamKey, x.DisplayName, x.TvgChno, x.GroupTitle, x.ChannelId)).ToArray());
        Assert.HasCount(2, (await test.Service.ListChannelsAsync(id!, default)).Single(x => x.ProviderDisplayName == "Alpha").Sources);
        var alpha = after.Single(x => x.GroupTitle == title && x.DisplayName.StartsWith("Alpha"));
        Assert.HasCount(2, (await test.ResolveAsync("profile-1", alpha.StreamKey)).Candidates!);

        // The group still gets the channels its provider adds, unless it was picked by hand.
        await test.Lineup.RefreshAsync(PrimaryPlaylist + Live("Sports", "Delta", "a", 3), BackupPlaylist);
        Assert.AreEqual(!custom, (await test.ReadLineupAsync()).Any(x => x.GroupTitle == title && x.DisplayName == "Delta"));
    }

    [TestMethod]
    [DataRow("include", true)]
    [DataRow("exclude", false)]
    public async Task ChannelList_EditsAndRemovesOnlyWhatTheMappingPutsInTheLineup(string decision, bool expected)
    {
        await using var test = await Setup.CreateAsync();
        var alpha = await test.IdAsync("Alpha");
        await using (var db = test.Lineup.Fixture.CreateDbContext())
        {
            var filter = await db.ProfileGroupFilters.FirstAsync(x => x.ProfileId == "profile-1" && x.ProviderGroup.ProviderId == "provider-a");
            filter.Decision = decision;
            await db.ProfileGroupChannelFilters.Where(x => x.ProviderChannelId == alpha).ExecuteDeleteAsync();
            db.ProfileGroupChannelFilters.Add(new ProfileGroupChannelFilter
            {
                ProfileGroupChannelFilterId = "filter-1", ProfileGroupFilterId = filter.ProfileGroupFilterId, ProviderChannelId = alpha,
                CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        Assert.AreEqual(expected, await test.ChannelList.UpdateOutputChannelAsync("profile-1", alpha, new UpdateOutputChannelRequest { ChannelNumber = 5 }, default));
        await using (var db = test.Lineup.Fixture.CreateDbContext())
            Assert.AreEqual(expected ? 5 : null, (await db.ProfileGroupChannelFilters.SingleAsync(x => x.ProviderChannelId == alpha)).ChannelNumber);

        Assert.AreEqual(expected, await test.ChannelList.RemoveOutputChannelAsync("profile-1", alpha, default));
        await using (var db = test.Lineup.Fixture.CreateDbContext())
            Assert.AreEqual(!expected, await db.ProfileGroupChannelFilters.AnyAsync(x => x.ProviderChannelId == alpha));
    }

    [TestMethod]
    public async Task SaveAsShared_WithNoChannels_IsRefusedAndLeavesTheGroupAlone()
    {
        await using var test = await Setup.CreateAsync();
        await test.Lineup.IncludeGroupsAsync("provider-a");
        await using (var db = test.Lineup.Fixture.CreateDbContext())
        {
            await db.ProfileGroupFilters.ExecuteUpdateAsync(s => s.SetProperty(x => x.ChannelMode, LineupReviewSemantics.GroupModeManualReview));
            await db.ProfileGroupChannelFilters.ExecuteDeleteAsync();
        }

        var (id, error) = await test.Service.SaveAsSharedAsync(
            "profile-1", new SaveAsSharedGroupRequest { GroupName = "Sports", Name = "shared-1", Replace = true }, default);

        Assert.IsNull(id);
        StringAssert.Contains(error, "no channels");
        Assert.IsEmpty(await test.Service.ListAsync(default));
        await using var check = test.Lineup.Fixture.CreateDbContext();
        Assert.IsTrue(await check.ProfileGroupFilters.AnyAsync(x => x.ProviderGroup.ProviderId == "provider-a" && x.Decision == "include"));
    }

    [TestMethod]
    public async Task LinkedGroup_AddsNewChannels_ButNotTheOnesRemoved()
    {
        await using var test = await Setup.CreateAsync();
        var group = await test.AddGroupAsync("sports", null);
        await test.Service.AddLinkAsync(group, (await test.Service.SearchLinksAsync(group, "sport", default)).First(x => x.ProviderName == "provider-a").ProviderGroupId, default);
        Assert.AreEqual(2, (await test.Service.ListAsync(default)).Single().PendingCount);

        await test.Service.UpdateAsync(group, new UpdateSharedGroupRequest { Name = "sports", ChannelMode = "all" }, default);
        await test.Service.RemoveChannelAsync((await test.ChannelAsync(group, "Alpha")).SharedGroupChannelId, default);
        await test.Lineup.RefreshAsync(PrimaryPlaylist + Live("Sports", "Delta", "a", 3), BackupPlaylist);

        CollectionAssert.AreEqual(new[] { "Charlie", "Delta" }, (await test.Service.ListChannelsAsync(group, default)).Select(x => x.DisplayName).ToArray());
    }

    [TestMethod]
    public async Task Copy_IsIndependent_AndAUsedGroupIsNotDeletedByAccident()
    {
        await using var test = await Setup.CreateAsync();
        var group = await test.AddGroupAsync("news1", "News", "Alpha", "Charlie");
        await test.SetSourcesAsync(group, "Alpha", "Alpha", "Bravo");
        await test.UseAsync("profile-1", group);

        Assert.IsNotNull((await test.Service.CopyAsync(group, "NEWS1", default)).Error, "Names are unique whatever their case.");
        var copy = (await test.Service.CopyAsync(group, "news2", default)).GroupId!;
        await test.Service.RemoveChannelAsync((await test.ChannelAsync(copy, "Charlie")).SharedGroupChannelId, default);

        Assert.HasCount(2, await test.Service.ListChannelsAsync(group, default));
        Assert.HasCount(2, (await test.Service.ListChannelsAsync(copy, default)).Single().Sources);

        StringAssert.Contains(await test.Service.DeleteAsync(group, evenIfUsed: false, default), "\"profile-1\"");
        Assert.IsNull(await test.Service.DeleteAsync(group, evenIfUsed: true, default));
        Assert.AreEqual("news2", (await test.Service.ListAsync(default)).Single().Name);
    }

    [TestMethod]
    public async Task ChannelsInASharedGroup_AreNotPurged()
    {
        await using var test = await Setup.CreateAsync();
        var group = await test.AddGroupAsync("news", null, "Alpha");
        await test.SetSourcesAsync(group, "Alpha", "Alpha", "Bravo");
        await using var db = test.Lineup.Fixture.CreateDbContext();
        await db.ProviderChannels.ExecuteUpdateAsync(s => s.SetProperty(x => x.Active, false).SetProperty(x => x.LastSeenUtc, DateTime.UtcNow.AddYears(-1)));

        foreach (var provider in new[] { "provider-a", "provider-b" })
            await SnapshotRefreshService.PurgeProviderGenerationsAsync(db, provider, 30, DateTime.UtcNow, default);

        CollectionAssert.AreEquivalent(new[] { "Alpha", "Bravo" }, await db.ProviderChannels.Select(x => x.DisplayName).ToListAsync());
    }

    internal sealed class Trigger : IRefreshTrigger
    {
        public List<string> Updated { get; } = [];
        public bool IsRefreshing => false;
        public DateTime? RefreshStartedAt => null;
        public string? CurrentActivity => null;
        public bool TriggerRefresh() => true;
        public bool TriggerBuildOnly() => true;
        public void QueueProfileUpdate(IReadOnlyCollection<string> profileIds, IReadOnlyCollection<string>? fetchProviderIds = null) => Updated.AddRange(profileIds);
        public void CancelRefresh() { }
    }

    private sealed class Setup(TwoProviders lineup, ServiceProvider services) : IAsyncDisposable
    {
        public TwoProviders Lineup { get; } = lineup;
        public Trigger Trigger { get; } = new();
        public SharedGroupService Service => field ??= new(services.GetRequiredService<IServiceScopeFactory>(), Trigger, new AppEventBus());

        public ChannelListPageService ChannelList => field ??= new(services.GetRequiredService<IServiceScopeFactory>(), new AppEventBus());

        /// <summary>Two synced providers. The profile lists nothing itself until its groups are included.</summary>
        public static async Task<Setup> CreateAsync()
        {
            var lineup = await TwoProviders.CreateAsync();
            await lineup.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
            return new Setup(lineup, new ServiceCollection().AddScoped(_ => lineup.Fixture.CreateDbContext()).BuildServiceProvider());
        }

        public async Task AddProfileAsync(string profileId, params string[] providerIds) => await Lineup.AddProfileAsync(profileId, providerIds);

        public Task<List<ChannelIndexEntry>> BuildAsync(string profileId = "profile-1") => Lineup.BuildAsync(profileId: profileId);

        public Task<List<ChannelIndexEntry>> ReadLineupAsync(string profileId = "profile-1") => Lineup.ReadLineupAsync(profileId);

        public async Task<string> IdAsync(string name)
        {
            await using var db = Lineup.Fixture.CreateDbContext();
            return await db.ProviderChannels.Where(x => x.DisplayName == name).Select(x => x.ProviderChannelId).SingleAsync();
        }

        public async Task<string> AddGroupAsync(string name, string? displayName, params string[] channels)
        {
            var (group, error) = await Service.CreateAsync(name, displayName, default);
            Assert.IsNull(error);
            await AddChannelsAsync(group!.SharedGroupId, channels);
            return group.SharedGroupId;
        }

        public async Task AddChannelsAsync(string groupId, params string[] channels)
        {
            foreach (var channel in channels)
                Assert.IsNull(await Service.AddChannelsAsync(groupId, [await IdAsync(channel)], default));
        }

        public async Task<SharedGroupChannelDto> ChannelAsync(string groupId, string name) =>
            (await Service.ListChannelsAsync(groupId, default)).Single(x => x.ProviderDisplayName == name);

        public async Task SetNumberAsync(string groupId, string name, int number) =>
            Assert.IsNull(await Service.UpdateChannelAsync(
                (await ChannelAsync(groupId, name)).SharedGroupChannelId, new UpdateSharedGroupChannelRequest { ChannelNumber = number }, default));

        public async Task SetSourcesAsync(string groupId, string name, params string[] sources)
        {
            var ids = new List<string>();
            foreach (var source in sources)
                ids.Add(await IdAsync(source));
            Assert.IsNull(await Service.SetSourcesAsync((await ChannelAsync(groupId, name)).SharedGroupChannelId, ids, default));
        }

        public async Task UseAsync(string profileId, string groupId)
        {
            var groups = (await Service.GetProfileGroupsAsync(profileId, default)).Groups;
            Assert.IsNull(await Service.SetProfileGroupsAsync(profileId, [.. groups, new ProfileGroupDto(string.Empty, groupId)], default));
        }

        public async Task<StreamResolveResult> ResolveAsync(string profileId, string streamKey)
        {
            await using var db = Lineup.Fixture.CreateDbContext();
            var context = new DefaultHttpContext();
            context.Request.Path = $"/live/{streamKey}";
            context.SetResolvedClientAccess(new ResolvedClientAccess(
                new AccessCredential("cred-1", "user", "hash", true, AccessCredentialAuthType.UsernamePassword),
                new AccessBinding("cred-1", profileId, [profileId], "hdhr-main"),
                ClientCredentialTransport.None,
                null));
            var result = await new StreamRequestResolver(db, NullLogger<StreamRequestResolver>.Instance).ResolveAsync(streamKey, context, default);
            Assert.IsTrue(result.IsSuccess, result.FailureMessage);
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await Lineup.DisposeAsync();
        }
    }
}
