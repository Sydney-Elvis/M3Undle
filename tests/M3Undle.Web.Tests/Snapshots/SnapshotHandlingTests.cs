using M3Undle.Core.M3u;
using M3Undle.Web.Api;
using M3Undle.Web.Application;
using M3Undle.Web.Tests.Stubs;
using M3Undle.Web.Tests.Notifications;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class SnapshotHandlingTests
{
    // -------------------------------------------------------------------------
    // UpsertProviderGroupsAsync
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task UpsertProviderGroups_NewEntries_CreatesGroups()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateDbContext();
        var channels = new[]
        {
            NewChannel("Sports News", "Sports"),
            NewChannel("World News", "News"),
        };

        await ProviderApiEndpoints.UpsertProviderGroupsAsync(db, "p1", channels, DateTime.UtcNow, CancellationToken.None);

        var groups = await db.ProviderGroups.OrderBy(x => x.RawName).ToListAsync();
        Assert.HasCount(2, groups);
        Assert.IsTrue(groups.All(x => x.Active));
        Assert.AreEqual("News", groups[0].RawName);
        Assert.AreEqual("Sports", groups[1].RawName);
    }

    [TestMethod]
    public async Task UpsertProviderGroups_Rerun_UpdatesLastSeen()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            await setup.SaveChangesAsync();
        }

        var firstTime = DateTime.UtcNow.AddHours(-1);
        var secondTime = DateTime.UtcNow;
        var channels = new[] { NewChannel("CNN", "News") };

        await using (var db1 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db1, "p1", channels, firstTime, CancellationToken.None);
        }

        await using (var db2 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db2, "p1", channels, secondTime, CancellationToken.None);
        }

        await using var verify = fixture.CreateDbContext();
        var group = await verify.ProviderGroups.SingleAsync();
        Assert.AreEqual(1, await verify.ProviderGroups.CountAsync());
        Assert.IsTrue(group.LastSeenUtc >= secondTime.AddSeconds(-1));
    }

    [TestMethod]
    public async Task UpsertProviderGroups_MissingFromNewRun_MarkedInactive()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            await setup.SaveChangesAsync();
        }

        var now = DateTime.UtcNow;

        await using (var db1 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(
                db1, "p1",
                [NewChannel("CNN", "News"), NewChannel("ESPN", "Sports")],
                now, CancellationToken.None);
        }

        await using (var db2 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(
                db2, "p1",
                [NewChannel("ESPN", "Sports")],
                now.AddHours(1), CancellationToken.None);
        }

        await using var verify = fixture.CreateDbContext();
        var groups = await verify.ProviderGroups.ToListAsync();
        Assert.IsFalse(groups.Single(x => x.RawName == "News").Active);
        Assert.IsTrue(groups.Single(x => x.RawName == "Sports").Active);
    }

    // -------------------------------------------------------------------------
    // UpsertProviderChannelsAsync
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task UpsertProviderChannels_WhitespaceKey_SavedAsNull()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            setup.FetchRuns.Add(NewFetchRun("f1", "p1"));
            await setup.SaveChangesAsync();
        }

        await using var db = fixture.CreateDbContext();
        var channels = new[]
        {
            new ParsedProviderChannel { ProviderChannelKey = "   ", DisplayName = "CNN", StreamUrl = "http://example.com/cnn", GroupTitle = "News" },
        };

        await ProviderApiEndpoints.UpsertProviderGroupsAsync(db, "p1", channels, DateTime.UtcNow, CancellationToken.None);
        await ProviderApiEndpoints.UpsertProviderChannelsAsync(db, "p1", "f1", channels, DateTime.UtcNow, CancellationToken.None);
        await db.SaveChangesAsync();

        var saved = await db.ProviderChannels.SingleAsync();
        Assert.IsNull(saved.ProviderChannelKey);
    }

    [TestMethod]
    public async Task UpsertProviderChannels_KeyedChannel_IsUpserted()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            setup.FetchRuns.Add(NewFetchRun("f1", "p1"));
            setup.FetchRuns.Add(NewFetchRun("f2", "p1"));
            await setup.SaveChangesAsync();
        }

        var first = new ParsedProviderChannel { ProviderChannelKey = "cnn.us", DisplayName = "CNN Old", StreamUrl = "http://old.com", GroupTitle = null };
        var updated = new ParsedProviderChannel { ProviderChannelKey = "cnn.us", DisplayName = "CNN New", StreamUrl = "http://new.com", GroupTitle = null };

        await using (var db1 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db1, "p1", [first], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db1, "p1", "f1", [first], DateTime.UtcNow, CancellationToken.None);
            await db1.SaveChangesAsync();
        }

        await using (var db2 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db2, "p1", [updated], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db2, "p1", "f2", [updated], DateTime.UtcNow, CancellationToken.None);
            await db2.SaveChangesAsync();
        }

        await using var verify = fixture.CreateDbContext();
        var saved = await verify.ProviderChannels.SingleAsync();
        Assert.AreEqual("cnn.us", saved.ProviderChannelKey);
        Assert.AreEqual("CNN New", saved.DisplayName);
        Assert.AreEqual("http://new.com", saved.StreamUrl);
    }

    [TestMethod]
    public async Task UpsertProviderChannels_KeysDifferingByWhitespace_AreDeduplicatedByNormalizedKey()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            setup.FetchRuns.Add(NewFetchRun("f1", "p1"));
            await setup.SaveChangesAsync();
        }

        var first = new ParsedProviderChannel { ProviderChannelKey = "cnn.us", DisplayName = "CNN One", StreamUrl = "http://one.example.com", GroupTitle = "News" };
        var second = new ParsedProviderChannel { ProviderChannelKey = " cnn.us ", DisplayName = "CNN Two", StreamUrl = "http://two.example.com", GroupTitle = "News" };

        await using (var db = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db, "p1", [first, second], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db, "p1", "f1", [first, second], DateTime.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await using var verify = fixture.CreateDbContext();
        var channels = await verify.ProviderChannels.ToListAsync();
        Assert.HasCount(1, channels);
        Assert.AreEqual("cnn.us", channels[0].ProviderChannelKey);
        Assert.AreEqual("CNN Two", channels[0].DisplayName);
        Assert.AreEqual("http://two.example.com", channels[0].StreamUrl);
    }

    [TestMethod]
    public async Task UpsertProviderChannels_NullKeyChannel_DeduplicatedByCompositeOnRerun()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            setup.FetchRuns.Add(NewFetchRun("f1", "p1"));
            setup.FetchRuns.Add(NewFetchRun("f2", "p1"));
            await setup.SaveChangesAsync();
        }

        var channel = new ParsedProviderChannel { ProviderChannelKey = null, DisplayName = "Unnamed Stream", StreamUrl = "http://example.com/s1", GroupTitle = "Sports" };

        await using (var db1 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db1, "p1", [channel], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db1, "p1", "f1", [channel], DateTime.UtcNow, CancellationToken.None);
            await db1.SaveChangesAsync();
        }

        await using (var db2 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db2, "p1", [channel], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db2, "p1", "f2", [channel], DateTime.UtcNow, CancellationToken.None);
            await db2.SaveChangesAsync();
        }

        await using var verify = fixture.CreateDbContext();
        Assert.AreEqual(1, await verify.ProviderChannels.CountAsync());
    }

    [TestMethod]
    public async Task UpsertProviderChannels_ChannelMissingFromNewRun_MarkedInactive()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Providers.Add(NewProvider("p1"));
            setup.FetchRuns.Add(NewFetchRun("f1", "p1"));
            setup.FetchRuns.Add(NewFetchRun("f2", "p1"));
            await setup.SaveChangesAsync();
        }

        var cnn = new ParsedProviderChannel { ProviderChannelKey = "cnn.us", DisplayName = "CNN", StreamUrl = "http://example.com/cnn", GroupTitle = "News" };
        var espn = new ParsedProviderChannel { ProviderChannelKey = "espn.hd", DisplayName = "ESPN", StreamUrl = "http://example.com/espn", GroupTitle = "Sports" };

        await using (var db1 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db1, "p1", [cnn, espn], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db1, "p1", "f1", [cnn, espn], DateTime.UtcNow, CancellationToken.None);
            await db1.SaveChangesAsync();
        }

        await using (var db2 = fixture.CreateDbContext())
        {
            await ProviderApiEndpoints.UpsertProviderGroupsAsync(db2, "p1", [espn], DateTime.UtcNow, CancellationToken.None);
            await ProviderApiEndpoints.UpsertProviderChannelsAsync(db2, "p1", "f2", [espn], DateTime.UtcNow, CancellationToken.None);
            await db2.SaveChangesAsync();
        }

        await using var verify = fixture.CreateDbContext();
        var channels = await verify.ProviderChannels.ToListAsync();
        Assert.IsFalse(channels.Single(x => x.ProviderChannelKey == "cnn.us").Active);
        Assert.IsTrue(channels.Single(x => x.ProviderChannelKey == "espn.hd").Active);
    }

    // -------------------------------------------------------------------------
    // SnapshotBuilder.RunAsync
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task SnapshotBuilder_NoActiveProvider_NoFetchRunCreated()
    {
        await using var fixture = await CreateFixtureAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(db, HttpStatusCode.OK, "", tempDir);
            await builder.RunAsync(CancellationToken.None);

            Assert.AreEqual(0, await db.FetchRuns.CountAsync());
            Assert.AreEqual(0, await db.Snapshots.CountAsync());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_FetchFails_RecordsFetchRunAsFail_NoSnapshot()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(db, HttpStatusCode.InternalServerError, "upstream error", tempDir);
            await builder.RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var fetchRun = await verify.FetchRuns.SingleAsync();
            Assert.AreEqual("fail", fetchRun.Status);
            Assert.IsNotNull(fetchRun.ErrorSummary);
            Assert.AreEqual(0, await verify.Snapshots.CountAsync());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_FetchFailureEventPublishFails_StillReturnsFailedRefresh()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(
                db,
                HttpStatusCode.InternalServerError,
                "upstream error",
                tempDir,
                new ThrowingEventService());

            var result = await builder.RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var fetchRun = await verify.FetchRuns.SingleAsync();
            Assert.IsFalse(result.Succeeded);
            Assert.AreEqual("fail", fetchRun.Status);
            Assert.AreEqual(0, await verify.Snapshots.CountAsync());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_FetchSucceeds_PromotesSnapshotToActive()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(db, HttpStatusCode.OK, SampleM3u, tempDir);
            await builder.RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var fetchRun = await verify.FetchRuns.SingleAsync();
            Assert.AreEqual("ok", fetchRun.Status);
            Assert.IsNull(fetchRun.ErrorSummary);

            var snapshot = await verify.Snapshots.SingleAsync();
            Assert.AreEqual("active", snapshot.Status);
            Assert.IsTrue(File.Exists(snapshot.ChannelIndexPath));
            Assert.IsTrue(File.Exists(snapshot.XmltvPath));

            var xmlBytes = await File.ReadAllBytesAsync(snapshot.XmltvPath);
            Assert.IsNotEmpty(xmlBytes);
            Assert.IsFalse(
                xmlBytes.Length >= 3 && xmlBytes[0] == 0xEF && xmlBytes[1] == 0xBB && xmlBytes[2] == 0xBF,
                "Snapshot XMLTV should be UTF-8 without BOM.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_InitialProviderSync_BaselinesReviewState()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                await CreateBuilder(db, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var filter = await verify.ProfileGroupFilters
                .Include(x => x.ProviderGroup)
                .SingleAsync(x => x.ProfileId == "profile-1" && x.ProviderGroup.RawName == "News");

            Assert.IsFalse(filter.IsNew);
            Assert.AreEqual(LineupReviewSemantics.GroupModeManualReview, filter.ChannelMode);
            Assert.AreEqual(LineupReviewSemantics.TrackingPolicyReview, filter.TrackingPolicy);
            Assert.IsFalse(filter.TrackNewChannels, "TrackNewChannels should default to false so no channel rows are created until user opts in.");

            // With TrackNewChannels = false (default), no channel rows should be created.
            var rows = await verify.ProfileGroupChannelFilters
                .Where(x => x.ProfileGroupFilterId == filter.ProfileGroupFilterId)
                .ToListAsync();

            Assert.HasCount(0, rows);
            Assert.AreEqual(0, await verify.ProfileGroupChannelFilters
                .CountAsync(x => x.State == LineupReviewSemantics.ChannelStatePending));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_SubsequentRefresh_QueuesOnlyNewGroupsAndChannels()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleNewGroupAndChannelM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var filters = await verify.ProfileGroupFilters
                .Include(x => x.ProviderGroup)
                .Where(x => x.ProfileId == "profile-1")
                .ToListAsync();

            Assert.IsFalse(filters.Single(x => x.ProviderGroup.RawName == "News").IsNew);
            Assert.IsTrue(filters.Single(x => x.ProviderGroup.RawName == "Sports").IsNew);

            // With TrackNewChannels = false (default on all groups), no channel rows are queued.
            var rows = await verify.ProfileGroupChannelFilters.ToListAsync();
            Assert.HasCount(0, rows);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_RefreshesActiveProfileProvidersBeforeStandbyProviders()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            var activeProfile = NewProfile("profile-active");
            activeProfile.IsActive = true;

            var standbyProvider = NewProvider("provider-standby");
            standbyProvider.Name = "aaa-standby";
            standbyProvider.PlaylistUrl = "http://standby.example/playlist.m3u";
            standbyProvider.XmltvUrl = "http://standby.example/xmltv.xml";

            var activeProvider = NewProvider("provider-active");
            activeProvider.Name = "zzz-active";
            activeProvider.PlaylistUrl = "http://active.example/playlist.m3u";
            activeProvider.XmltvUrl = "http://active.example/xmltv.xml";

            var unlinkedProvider = NewProvider("provider-unlinked");
            unlinkedProvider.Name = "aaa-unlinked";
            unlinkedProvider.PlaylistUrl = "http://unlinked.example/playlist.m3u";
            unlinkedProvider.XmltvUrl = "http://unlinked.example/xmltv.xml";

            setup.Profiles.AddRange(
                activeProfile,
                NewProfile("profile-standby"));
            setup.Providers.AddRange(
                standbyProvider,
                activeProvider,
                unlinkedProvider);
            setup.ProfileProviders.AddRange(
                NewProfileProvider("provider-standby", "profile-standby"),
                NewProfileProvider("provider-active", "profile-active"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var handler = new TrackingHttpMessageHandler();
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(db, HttpStatusCode.OK, SampleM3u, tempDir, handler: handler);
            await builder.RunAsync(CancellationToken.None);

            CollectionAssert.AreEqual(
                new[] { "active.example", "standby.example" },
                handler.PlaylistRequestHosts);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_ProviderBackOnline_PublishesOnlyOnceForCurrentFailure()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var eventService = new RecoveryTrackingEventService();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleM3u, tempDir, eventService)
                    .RunAsync(CancellationToken.None);
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleM3u, tempDir, eventService)
                    .RunAsync(CancellationToken.None);
            }

            Assert.AreEqual(1, eventService.ProviderBackOnlinePublishCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_SecondIdenticalFetch_DoesNotCreateNewSnapshot()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var snapshots = await verify.Snapshots.OrderByDescending(x => x.CreatedUtc).ToListAsync();
            Assert.HasCount(1, snapshots);
            Assert.AreEqual("active", snapshots[0].Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_SecondChangedFetch_ArchivesPreviousSnapshot()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var configure = fixture.CreateDbContext())
            {
                var group = await configure.ProviderGroups.SingleAsync(x => x.ProviderId == "provider-1" && x.RawName == "News");
                var filter = await configure.ProfileGroupFilters
                    .SingleAsync(x => x.ProfileId == "profile-1" && x.ProviderGroupId == group.ProviderGroupId);

                filter.Decision = LineupReviewSemantics.GroupDecisionInclude;
                filter.OutputName = "News";
                filter.ChannelMode = LineupReviewSemantics.GroupModeAutoUpdate;
                filter.TrackingPolicy = LineupReviewSemantics.TrackingPolicyAutoAddAll;
                filter.TrackNewChannels = false;
                filter.UpdatedUtc = DateTime.UtcNow;

                var channelRows = await configure.ProfileGroupChannelFilters
                    .Where(x => x.ProfileGroupFilterId == filter.ProfileGroupFilterId)
                    .ToListAsync();

                foreach (var channelRow in channelRows)
                {
                    channelRow.State = LineupReviewSemantics.ChannelStateIncluded;
                    channelRow.UpdatedUtc = DateTime.UtcNow;
                }

                await configure.SaveChangesAsync();
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleUpdatedM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var snapshots = await verify.Snapshots.OrderByDescending(x => x.CreatedUtc).ToListAsync();
            Assert.HasCount(2, snapshots);
            Assert.AreEqual("active", snapshots[0].Status);
            Assert.AreEqual("archived", snapshots[1].Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_IgnoresDormantCatalogGroupExclusion_WhenVodAndSeriesEnabled()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            provider.IncludeSeries = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleMixedM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var verify1 = fixture.CreateDbContext())
            {
                var active1 = await verify1.Snapshots.SingleAsync(x => x.Status == "active");
                Assert.AreEqual(2, active1.ChannelCountPublished, "First build should publish VOD+series passthrough while live remains unmapped.");

                var catalogItems = await verify1.CatalogItems
                    .AsNoTracking()
                    .OrderBy(x => x.ContentType)
                    .ToListAsync();
                Assert.HasCount(2, catalogItems);
                Assert.IsTrue(catalogItems.All(x => !x.ProviderItemKey.Contains("user/pass", StringComparison.Ordinal)));
                Assert.AreEqual(1, catalogItems.Single(x => x.ContentType == "series").EpisodeCount);
            }

            await using (var edit = fixture.CreateDbContext())
            {
                var newsFilter = await edit.ProfileGroupFilters
                    .Include(x => x.ProviderGroup)
                    .SingleAsync(x => x.ProfileId == "profile-1" && x.ProviderGroup.RawName == "News");
                newsFilter.Decision = LineupReviewSemantics.GroupDecisionInclude;
                newsFilter.IsNew = false;
                newsFilter.UpdatedUtc = DateTime.UtcNow;

                // Catalog decisions use their own slim rows rather than the live mapping table.
                var catalogFilterCount = await edit.ProfileGroupFilters
                    .CountAsync(x => x.ProfileId == "profile-1"
                                  && (x.ProviderGroup.RawName == "Movies" || x.ProviderGroup.RawName == "Series"));
                Assert.AreEqual(0, catalogFilterCount, "VOD/series groups should not receive group filters.");

                var seriesGroup = await edit.ProviderGroups.SingleAsync(x =>
                    x.ProviderId == "provider-1"
                    && x.RawName == "Series"
                    && x.ContentType == "series");
                edit.ProfileCatalogGroupFilters.Add(new ProfileCatalogGroupFilter
                {
                    ProfileCatalogGroupFilterId = Guid.NewGuid().ToString(),
                    ProfileId = "profile-1",
                    ProviderGroupId = seriesGroup.ProviderGroupId,
                    Decision = LineupReviewSemantics.GroupDecisionExclude,
                    IsNew = false,
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                });

                // Since TrackNewChannels = false by default, no channel rows were auto-created.
                // Directly insert included rows for the live news channels.
                var nowEdit = DateTime.UtcNow;
                var newsChannelIds = await edit.ProviderChannels
                    .AsNoTracking()
                    .Where(x => x.ProviderGroupId == newsFilter.ProviderGroupId && x.Active && x.ContentType == "live")
                    .Select(x => x.ProviderChannelId)
                    .ToListAsync();
                foreach (var channelId in newsChannelIds)
                {
                    edit.ProfileGroupChannelFilters.Add(new ProfileGroupChannelFilter
                    {
                        ProfileGroupChannelFilterId = Guid.NewGuid().ToString(),
                        ProfileGroupFilterId = newsFilter.ProfileGroupFilterId,
                        ProviderChannelId = channelId,
                        State = LineupReviewSemantics.ChannelStateIncluded,
                        CreatedUtc = nowEdit,
                        UpdatedUtc = nowEdit,
                    });
                }

                await edit.SaveChangesAsync();
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleMixedM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify2 = fixture.CreateDbContext();
            var active2 = await verify2.Snapshots
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();
            Assert.AreEqual(3, active2.ChannelCountPublished,
                "A profile set to all categories publishes everything, whatever rows an early beta left behind.");

            await using (var db3 = fixture.CreateDbContext())
            {
                await CreateBuilder(db3, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify3 = fixture.CreateDbContext();
            Assert.AreEqual(0, await verify3.CatalogItems.CountAsync(x => x.Active),
                "A successful refresh that no longer returns catalog items must deactivate stale browse rows.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // Regression for the bug where build-only silently published zero VOD/series channels when
    // it ran after a process restart (nothing survived in SnapshotRefreshService's in-memory
    // channel cache). VOD rebuilds from CatalogItem.StreamUrl and M3U-native series episodes
    // rebuild from CatalogSeriesEpisode — both durable — so a brand new SnapshotBuilder instance
    // with no shared in-memory state must still publish them.
    [TestMethod]
    public async Task SnapshotBuilder_BuildOnly_RebuildsVodAndM3uSeries_WithNoInMemoryCache()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            provider.IncludeSeries = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            // Full fetch — populates CatalogItem (with StreamUrl for the VOD row) and
            // CatalogSeriesEpisode (the M3U series' one episode), then publishes the first snapshot.
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleMixedM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var verify1 = fixture.CreateDbContext())
            {
                var active1 = await verify1.Snapshots.SingleAsync(x => x.Status == "active");
                Assert.AreEqual(1, active1.VodChannelCount);
                Assert.AreEqual(1, active1.SeriesChannelCount);

                var episode = await verify1.CatalogSeriesEpisodes.SingleAsync();
                Assert.AreEqual("http://example.com/series/user/pass/300.mkv", episode.StreamUrl);
            }

            // Build-only on a brand new SnapshotBuilder instance — no shared state with the
            // instance above, simulating a process restart between the fetch and this build.
            await using (var db2 = fixture.CreateDbContext())
            {
                var result = await CreateBuilder(db2, HttpStatusCode.OK, SampleMixedM3u, tempDir)
                    .BuildOnlyAsync(CancellationToken.None);
                Assert.IsTrue(result.Succeeded, result.ErrorSummary);
            }

            await using var verify2 = fixture.CreateDbContext();
            var active2 = await verify2.Snapshots
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();
            Assert.AreEqual(1, active2.VodChannelCount,
                "Build-only must rebuild VOD from persisted CatalogItem data even with no in-memory fetch cache.");
            Assert.AreEqual(1, active2.SeriesChannelCount,
                "Build-only must rebuild M3U-native series episodes from CatalogSeriesEpisode even with no in-memory fetch cache.");

            // A subsequent full fetch that no longer returns the episode must deactivate its
            // CatalogSeriesEpisode row rather than leaving it stale forever.
            await using (var db3 = fixture.CreateDbContext())
            {
                await CreateBuilder(db3, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify3 = fixture.CreateDbContext();
            Assert.AreEqual(0, await verify3.CatalogSeriesEpisodes.CountAsync(x => x.Active),
                "A successful refresh that no longer returns a series episode must deactivate its stale row.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // A finished series expansion is published by a build, so the build must give the lineup the next
    // refresh gives: same titles, groups and stream keys, whatever shape the provider's catalog is in.
    [TestMethod]
    public async Task SnapshotBuilder_BuildOnly_AfterSeriesExpansion_MatchesNextRefresh()
    {
        var previousKey = Environment.GetEnvironmentVariable("M3UNDLE_ENCRYPTION_KEY");
        Environment.SetEnvironmentVariable("M3UNDLE_ENCRYPTION_KEY", Convert.ToBase64String(new byte[32]));
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using var fixture = await CreateFixtureAsync();
            await using (var setup = fixture.CreateDbContext())
            {
                setup.Profiles.Add(NewProfile("profile-1"));
                var provider = NewProvider("provider-1");
                provider.XtreamBaseUrl = "http://panel.example.invalid";
                provider.XtreamUsername = "user";
                provider.XtreamEncryptedPassword = new SecretEncryptionService(
                    new EnvironmentVariableService(NullLogger<EnvironmentVariableService>.Instance)).Encrypt("pass");
                provider.IncludeVod = true;
                provider.IncludeSeries = true;
                setup.Providers.Add(provider);
                setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
                await setup.SaveChangesAsync();
            }

            async Task<List<string>> PublishAsync(Func<SnapshotBuilder, Task> run)
            {
                await using (var db = fixture.CreateDbContext())
                    await run(CreateBuilder(db, HttpStatusCode.OK, "", tempDir, handler: new CatalogPanelHandler()));
                await using var read = fixture.CreateDbContext();
                var path = (await read.Snapshots.SingleAsync(x => x.Status == "active")).ChannelIndexPath;
                var lines = new List<string>();
                await foreach (var x in ChannelIndexStore.StreamAllAsync(path, CancellationToken.None))
                    lines.Add($"{x.StreamKey}|{x.DisplayName}|{x.GroupTitle}|{x.StreamUrl}");
                lines.Sort(StringComparer.Ordinal);
                return lines;
            }

            var first = await PublishAsync(b => b.RunAsync(CancellationToken.None));
            Assert.HasCount(2, first, "Two movies; no episodes are known yet.");

            await using (var db = fixture.CreateDbContext())
            {
                foreach (var id in new[] { 1, 2 })
                    db.XtreamSeriesCache.Add(new XtreamSeriesCache
                    {
                        ProviderId = "provider-1",
                        SeriesId = id,
                        LastModifiedEpoch = 100,
                        EpisodesJson = """{"episodes":{"1":[{"id":"#1","episode_num":1,"title":"Pilot"},{"id":"#2","episode_num":2,"title":"Second"}]}}""".Replace("#", id.ToString()),
                    });
                await db.SaveChangesAsync();
            }

            var built = await PublishAsync(b => b.BuildOnlyAsync(CancellationToken.None));
            Assert.HasCount(6, built);
            Assert.IsEmpty(first.Except(built).ToList(), "Nothing already published may move or disappear.");
            await using (var db = fixture.CreateDbContext())
                CollectionAssert.AreEqual(new[] { 2, 2 },
                    await db.CatalogItems.Where(x => x.ContentType == "series").Select(x => x.EpisodeCount).ToArrayAsync());

            CollectionAssert.AreEqual(built, await PublishAsync(b => b.RunAsync(CancellationToken.None)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("M3UNDLE_ENCRYPTION_KEY", previousKey);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // The stored catalog does not hold a playlist movie's tvg-id, which its key is made from.
    [TestMethod]
    public async Task SnapshotBuilder_BuildOnly_KeepsThePublishedKeyOfAPlaylistMovieWithATvgId()
    {
        const string playlist = "#EXTM3U\n#EXTINF:-1 tvg-id=\"movie.one\" group-title=\"Movies\",Movie One\nhttp://example.com/movie/user/pass/200.mkv\n";
        await using var fixture = await CreateFixtureAsync();
        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            var keys = new List<string>();
            foreach (var buildOnly in new[] { false, true, false })
            {
                await using (var db = fixture.CreateDbContext())
                {
                    var builder = CreateBuilder(db, HttpStatusCode.OK, playlist, tempDir);
                    await (buildOnly ? (Task)builder.BuildOnlyAsync(CancellationToken.None) : builder.RunAsync(CancellationToken.None));
                }

                await using var read = fixture.CreateDbContext();
                var path = (await read.Snapshots.SingleAsync(x => x.Status == "active")).ChannelIndexPath;
                await foreach (var entry in ChannelIndexStore.StreamAllAsync(path, CancellationToken.None))
                    keys.Add(entry.StreamKey);
            }

            Assert.HasCount(3, keys);
            Assert.HasCount(1, keys.Distinct().ToList());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // One movie and one series have no category; the others have spaces around their name.
    private sealed class CatalogPanelHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = url[(url.IndexOf("action=", StringComparison.Ordinal) + 7)..] switch
            {
                "get_live_categories" or "get_vod_categories" or "get_series_categories" => """[{"category_id":"1","category_name":"Category"}]""",
                "get_live_streams" => """[{"stream_id":1,"name":"Live One","category_id":"1"}]""",
                "get_vod_streams" => """[{"stream_id":2,"name":" Movie One ","category_id":"1"},{"stream_id":3,"name":"Movie Two"}]""",
                "get_series" => """[{"series_id":1,"name":" Show One ","category_id":"1","last_modified":"100"},{"series_id":2,"name":"Show Two","last_modified":"100"}]""",
                _ => """{"user_info":{"auth":1,"status":"Active"}}""",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_SplitsSameNamedGroups_ByContentType()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            provider.IncludeSeries = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                await CreateBuilder(db, HttpStatusCode.OK, SampleSameNameAcrossContentTypesM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();

            // One "Comedy" category per content type, not a single collapsed row.
            var comedyGroups = await verify.ProviderGroups
                .AsNoTracking()
                .Where(x => x.ProviderId == "provider-1" && x.RawName == "Comedy")
                .OrderBy(x => x.ContentType)
                .ToListAsync();

            CollectionAssert.AreEqual(
                new[] { "live", "series", "vod" },
                comedyGroups.Select(x => x.ContentType).ToArray(),
                "Same-named live/VOD/series categories must be distinct group rows.");

            // Each row counts only its own content type — no summing across kinds.
            foreach (var group in comedyGroups)
                Assert.AreEqual(1, group.ChannelCount, $"Comedy/{group.ContentType} should count only its own items.");

            // Only the live row is mappable, so only it receives a filter row. A user excluding
            // live "Comedy" must not be silently deciding anything about catalog "Comedy".
            var filters = await verify.ProfileGroupFilters
                .AsNoTracking()
                .Include(x => x.ProviderGroup)
                .Where(x => x.ProfileId == "profile-1" && x.ProviderGroup.RawName == "Comedy")
                .ToListAsync();

            Assert.AreEqual(1, filters.Count, "Only the live Comedy group should be mappable.");
            Assert.AreEqual("live", filters[0].ProviderGroup.ContentType);

            // The persisted live channel must attach to the live row, never a catalog row.
            var liveGroupId = comedyGroups.Single(x => x.ContentType == "live").ProviderGroupId;
            var persisted = await verify.ProviderChannels
                .AsNoTracking()
                .Where(x => x.ProviderId == "provider-1")
                .ToListAsync();

            Assert.AreEqual(1, persisted.Count, "Only live channels are persisted.");
            Assert.AreEqual(liveGroupId, persisted[0].ProviderGroupId);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_UpgradeReusesLegacyMixedGroupAndPreservesFilter()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            provider.IncludeSeries = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            setup.ProviderGroups.Add(new ProviderGroup
            {
                ProviderGroupId = "legacy-comedy",
                ProviderId = "provider-1",
                RawName = "Comedy",
                ContentType = "mixed",
                ChannelCount = 3,
                Active = true,
                FirstSeenUtc = DateTime.UtcNow.AddDays(-1),
                LastSeenUtc = DateTime.UtcNow.AddDays(-1),
            });
            setup.ProfileGroupFilters.Add(new ProfileGroupFilter
            {
                ProfileGroupFilterId = "legacy-comedy-filter",
                ProfileId = "profile-1",
                ProviderGroupId = "legacy-comedy",
                Decision = "exclude",
                ChannelMode = "all",
                TrackingPolicy = "review",
                OutputName = "My Comedy",
                CreatedUtc = DateTime.UtcNow.AddDays(-1),
                UpdatedUtc = DateTime.UtcNow.AddDays(-1),
            });
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                var result = await CreateBuilder(db, HttpStatusCode.OK, SampleSameNameAcrossContentTypesM3u, tempDir)
                    .RunAsync(CancellationToken.None);
                Assert.IsTrue(result.Succeeded, result.ErrorSummary);
            }

            await using var verify = fixture.CreateDbContext();
            var comedyGroups = await verify.ProviderGroups
                .AsNoTracking()
                .Where(x => x.ProviderId == "provider-1" && x.RawName == "Comedy")
                .OrderBy(x => x.ContentType)
                .ToListAsync();

            CollectionAssert.AreEqual(
                new[] { "live", "series", "vod" },
                comedyGroups.Select(x => x.ContentType).ToArray());

            var liveGroup = comedyGroups.Single(x => x.ContentType == "live");
            Assert.AreEqual("legacy-comedy", liveGroup.ProviderGroupId, "The legacy row ID should become the live row.");

            var filters = await verify.ProfileGroupFilters
                .AsNoTracking()
                .Include(x => x.ProviderGroup)
                .Where(x => x.ProfileId == "profile-1" && x.ProviderGroup.RawName == "Comedy")
                .ToListAsync();

            Assert.AreEqual(1, filters.Count, "Upgrade must not create a duplicate same-named live filter.");
            Assert.AreEqual("legacy-comedy-filter", filters[0].ProfileGroupFilterId);
            Assert.AreEqual("exclude", filters[0].Decision);
            Assert.AreEqual("My Comedy", filters[0].OutputName);
            Assert.AreEqual("live", filters[0].ProviderGroup.ContentType);

            var active = await verify.Snapshots
                .AsNoTracking()
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();
            Assert.AreEqual(0, active.LiveChannelCount, "The preserved exclusion should still remove live Comedy.");
            Assert.AreEqual(1, active.VodChannelCount);
            Assert.AreEqual(1, active.SeriesChannelCount);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_BuildOnly_HonorsLegacyMixedLiveFilterBeforeRefresh()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            setup.FetchRuns.Add(NewFetchRun("fetch-1", "provider-1"));
            setup.ProviderGroups.Add(new ProviderGroup
            {
                ProviderGroupId = "legacy-news",
                ProviderId = "provider-1",
                RawName = "News",
                ContentType = "mixed",
                ChannelCount = 1,
                Active = true,
                FirstSeenUtc = DateTime.UtcNow.AddDays(-1),
                LastSeenUtc = DateTime.UtcNow.AddDays(-1),
            });
            setup.ProviderChannels.Add(new ProviderChannel
            {
                ProviderChannelId = "news-channel",
                ProviderId = "provider-1",
                DisplayName = "Live News",
                StreamUrl = "http://example.com/live/user/pass/100.ts",
                GroupTitle = "News",
                ProviderGroupId = "legacy-news",
                Active = true,
                ContentType = "live",
                LastFetchRunId = "fetch-1",
                FirstSeenUtc = DateTime.UtcNow.AddDays(-1),
                LastSeenUtc = DateTime.UtcNow.AddDays(-1),
            });
            setup.ProfileGroupFilters.Add(new ProfileGroupFilter
            {
                ProfileGroupFilterId = "legacy-news-filter",
                ProfileId = "profile-1",
                ProviderGroupId = "legacy-news",
                Decision = "include",
                ChannelMode = "all",
                TrackingPolicy = "review",
                CreatedUtc = DateTime.UtcNow.AddDays(-1),
                UpdatedUtc = DateTime.UtcNow.AddDays(-1),
            });
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                var result = await CreateBuilder(db, HttpStatusCode.OK, "<tv></tv>", tempDir)
                    .BuildOnlyAsync(CancellationToken.None);
                Assert.IsTrue(result.Succeeded, result.ErrorSummary);
            }

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots
                .AsNoTracking()
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();

            Assert.AreEqual(1, active.LiveChannelCount,
                "Build-only must continue treating a legacy mixed group as its live mapping until refresh upgrades it.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_ExcludingLiveGroup_DoesNotAffectSameNamedCatalogGroup()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            provider.IncludeSeries = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleSameNameAcrossContentTypesM3u, tempDir).RunAsync(CancellationToken.None);
            }

            // Exclude the live "Comedy" group — the catalog items sharing that name must survive.
            await using (var edit = fixture.CreateDbContext())
            {
                var liveComedy = await edit.ProfileGroupFilters
                    .Include(x => x.ProviderGroup)
                    .SingleAsync(x => x.ProfileId == "profile-1"
                                   && x.ProviderGroup.RawName == "Comedy"
                                   && x.ProviderGroup.ContentType == "live");
                liveComedy.Decision = "exclude";
                liveComedy.UpdatedUtc = DateTime.UtcNow;
                await edit.SaveChangesAsync();
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleSameNameAcrossContentTypesM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots
                .AsNoTracking()
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();

            Assert.AreEqual(1, active.VodChannelCount, "Excluding live Comedy must not drop VOD Comedy.");
            Assert.AreEqual(1, active.SeriesChannelCount, "Excluding live Comedy must not drop series Comedy.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_DoesNotCollapseDistinctVodItems_WithSameTvgId()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            var provider = NewProvider("provider-1");
            provider.IncludeVod = true;
            setup.Providers.Add(provider);
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
            {
                await CreateBuilder(db, HttpStatusCode.OK, SampleDuplicateVodTvgIdM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots.SingleAsync(x => x.Status == "active");
            Assert.AreEqual(2, active.ChannelCountPublished, "Distinct VOD items with same tvg-id should both be published.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_PreservesExactDuplicateLiveRows()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            // First run discovers groups/channels and creates pending filters.
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleDuplicateLiveRowsM3u, tempDir).RunAsync(CancellationToken.None);
            }

            // Activate the group and select all its channels for live output.
            await using (var edit = fixture.CreateDbContext())
            {
                var filter = await edit.ProfileGroupFilters
                    .Include(x => x.ProviderGroup)
                    .SingleAsync(x => x.ProfileId == "profile-1" && x.ProviderGroup.RawName == "USA FOX");
                filter.Decision = LineupReviewSemantics.GroupDecisionInclude;
                filter.IsNew = false;
                filter.UpdatedUtc = DateTime.UtcNow;

                // Since TrackNewChannels = false by default, no channel rows were auto-created.
                // Directly insert included rows for the live fox channels.
                var nowEdit = DateTime.UtcNow;
                var foxChannelIds = await edit.ProviderChannels
                    .AsNoTracking()
                    .Where(x => x.ProviderGroupId == filter.ProviderGroupId && x.Active && x.ContentType == "live")
                    .Select(x => x.ProviderChannelId)
                    .ToListAsync();
                foreach (var channelId in foxChannelIds)
                {
                    edit.ProfileGroupChannelFilters.Add(new ProfileGroupChannelFilter
                    {
                        ProfileGroupChannelFilterId = Guid.NewGuid().ToString(),
                        ProfileGroupFilterId = filter.ProfileGroupFilterId,
                        ProviderChannelId = channelId,
                        State = LineupReviewSemantics.ChannelStateIncluded,
                        CreatedUtc = nowEdit,
                        UpdatedUtc = nowEdit,
                    });
                }

                await edit.SaveChangesAsync();
            }

            // Second run should keep both exact-duplicate rows.
            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleDuplicateLiveRowsM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();
            Assert.AreEqual(2, active.ChannelCountPublished, "Exact duplicate live rows should be preserved to match provider output.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_PreservesSameChannelAcrossDifferentGroups()
    {
        await using var fixture = await CreateFixtureAsync();

        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db1 = fixture.CreateDbContext())
            {
                await CreateBuilder(db1, HttpStatusCode.OK, SampleSameLiveChannelDifferentGroupsM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using (var edit = fixture.CreateDbContext())
            {
                var filters = await edit.ProfileGroupFilters
                    .Include(x => x.ProviderGroup)
                    .Where(x => x.ProfileId == "profile-1"
                             && (x.ProviderGroup.RawName == "USA FOX" || x.ProviderGroup.RawName == "USA ABC"))
                    .ToListAsync();
                // Since TrackNewChannels = false by default, no channel rows were auto-created.
                // Directly insert included rows for each group's live channels.
                var nowEdit = DateTime.UtcNow;
                foreach (var filter in filters)
                {
                    filter.Decision = LineupReviewSemantics.GroupDecisionInclude;
                    filter.IsNew = false;
                    filter.UpdatedUtc = nowEdit;

                    var channelIds = await edit.ProviderChannels
                        .AsNoTracking()
                        .Where(x => x.ProviderGroupId == filter.ProviderGroupId && x.Active && x.ContentType == "live")
                        .Select(x => x.ProviderChannelId)
                        .ToListAsync();
                    foreach (var channelId in channelIds)
                    {
                        edit.ProfileGroupChannelFilters.Add(new ProfileGroupChannelFilter
                        {
                            ProfileGroupChannelFilterId = Guid.NewGuid().ToString(),
                            ProfileGroupFilterId = filter.ProfileGroupFilterId,
                            ProviderChannelId = channelId,
                            State = LineupReviewSemantics.ChannelStateIncluded,
                            CreatedUtc = nowEdit,
                            UpdatedUtc = nowEdit,
                        });
                    }
                }

                await edit.SaveChangesAsync();
            }

            await using (var db2 = fixture.CreateDbContext())
            {
                await CreateBuilder(db2, HttpStatusCode.OK, SampleSameLiveChannelDifferentGroupsM3u, tempDir).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots
                .Where(x => x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();

            Assert.AreEqual(2, active.ChannelCountPublished, "Same channel identity in different groups should be preserved in both groups.");

            // channel_index.ndjson is NDJSON — one JSON object per line, not a JSON array
            var lines = await File.ReadAllLinesAsync(active.ChannelIndexPath);
            var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var entries = lines
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => System.Text.Json.JsonSerializer.Deserialize<ChannelIndexEntry>(l, opts)!)
                .ToList();
            Assert.HasCount(2, entries);
            Assert.AreEqual(1, entries.Count(x => x.GroupTitle == "USA FOX"));
            Assert.AreEqual(1, entries.Count(x => x.GroupTitle == "USA ABC"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task SnapshotBuilder_BuildOnly_RecompilesFromCache_AndFetchesOnlyCacheMissingSources()
    {
        // Regression: build-only carried forward the previous snapshot's guide.xml verbatim.
        // After a user selected a new channel, the output changed but that channel was missing
        // from the guide even when a valid cached EPG file and mapping existed.
        await using var fixture = await CreateFixtureAsync();

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var epgCacheDir = Path.Combine(tempDir, "epg-cache");
        var oldSnapDir = Path.Combine(tempDir, "old-snap");

        const string epgSourceId = "epgsrc-1";
        const string xmltvChannelId = "CBS.us";
        const string providerChannelId = "ch-cbs";
        const string fetchRunId = "run-1";
        var lastEpgSuccessUtc = DateTime.UtcNow.AddHours(-2);
        var programmeStart = DateTime.UtcNow.AddMinutes(-30);
        var programmeStop = programmeStart.AddHours(1);

        var oldGuide =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv>" +
            "<channel id=\"OLD.us\"><display-name>Old channel</display-name></channel>" +
            "<programme start=\"20260501060000 +0000\" stop=\"20260501070000 +0000\" channel=\"OLD.us\">" +
            "<title>Old programme</title></programme></tv>";
        var cachedXmltv =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv>" +
            $"<channel id=\"{xmltvChannelId}\"><display-name>CBS</display-name></channel>" +
            $"<programme start=\"{programmeStart:yyyyMMddHHmmss} +0000\" stop=\"{programmeStop:yyyyMMddHHmmss} +0000\" channel=\"{xmltvChannelId}\">" +
            "<title>Morning News</title></programme></tv>";

        try
        {
            Directory.CreateDirectory(epgCacheDir);
            Directory.CreateDirectory(oldSnapDir);

            // Write cached EPG (simulates a previously fetched + stored upstream guide)
            await File.WriteAllTextAsync(Path.Combine(epgCacheDir, $"{epgSourceId}.xml"), cachedXmltv);

            // Write a non-empty guide that the previous snapshot points at.
            var oldGuidePath = Path.Combine(oldSnapDir, "guide.xml");
            await File.WriteAllTextAsync(oldGuidePath, oldGuide);

            await using (var setup = fixture.CreateDbContext())
            {
                setup.Profiles.Add(NewProfile("profile-1"));
                setup.Providers.Add(NewProvider("provider-1"));
                setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
                setup.FetchRuns.Add(NewFetchRun(fetchRunId, "provider-1"));

                setup.ProviderGroups.Add(new ProviderGroup
                {
                    ProviderGroupId = "grp-1",
                    ProviderId = "provider-1",
                    RawName = "Live",
                    Active = true,
                    FirstSeenUtc = DateTime.UtcNow,
                    LastSeenUtc = DateTime.UtcNow,
                });

                setup.ProviderChannels.Add(new ProviderChannel
                {
                    ProviderChannelId = providerChannelId,
                    ProviderId = "provider-1",
                    DisplayName = "CBS",
                    TvgId = xmltvChannelId,
                    StreamUrl = "http://example.com/live/user/pass/cbs.ts",
                    GroupTitle = "Live",
                    ProviderGroupId = "grp-1",
                    Active = true,
                    ContentType = "live",
                    LastFetchRunId = fetchRunId,
                    FirstSeenUtc = DateTime.UtcNow,
                    LastSeenUtc = DateTime.UtcNow,
                });

                // Same name as the guide channel; only the one in the lineup may be matched to it.
                foreach (var (id, groupTitle) in new[] { ("ch-auto", "Live"), ("ch-not-in-lineup", "Other") })
                    setup.ProviderChannels.Add(new ProviderChannel
                    {
                        ProviderChannelId = id,
                        ProviderId = "provider-1",
                        DisplayName = "CBS",
                        StreamUrl = $"http://example.com/live/user/pass/{id}.ts",
                        GroupTitle = groupTitle,
                        Active = true,
                        ContentType = "live",
                        LastFetchRunId = fetchRunId,
                        FirstSeenUtc = DateTime.UtcNow,
                        LastSeenUtc = DateTime.UtcNow,
                    });

                // ChannelMode = "all" (GroupModeAutoUpdate): all live channels auto-included without
                // needing per-channel ProfileGroupChannelFilter rows.
                setup.ProfileGroupFilters.Add(new ProfileGroupFilter
                {
                    ProfileGroupFilterId = "pgf-1",
                    ProfileId = "profile-1",
                    ProviderGroupId = "grp-1",
                    Decision = "include",
                    ChannelMode = "all",
                    TrackingPolicy = "review",
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                });

                setup.EpgSources.Add(new EpgSource
                {
                    EpgSourceId = epgSourceId,
                    ProviderId = "provider-1",
                    Name = "Test EPG",
                    Kind = "xmltv_url",
                    UrlOrPath = "http://example.com/xmltv.xml",
                    Priority = 10,
                    Enabled = true,
                    LastSuccessUtc = lastEpgSuccessUtc,
                    RefreshIntervalHours = 24,
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                });

                setup.EpgChannelMappings.Add(new EpgChannelMapping
                {
                    EpgChannelMappingId = "map-1",
                    ProfileId = "profile-1",
                    ProviderChannelId = providerChannelId,
                    EpgSourceId = epgSourceId,
                    XmltvChannelId = xmltvChannelId,
                    MappingMode = "manual",
                    Confidence = 1.0f,
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                });

                // Previous active snapshot whose guide has unrelated programme data.
                setup.Snapshots.Add(new Snapshot
                {
                    SnapshotId = "snap-old",
                    ProfileId = "profile-1",
                    Status = "active",
                    CreatedUtc = DateTime.UtcNow.AddHours(-1),
                    XmltvPath = oldGuidePath,
                    // .idx file won't exist → SnapshotChangeClassifier returns null → always creates new snapshot
                    ChannelIndexPath = Path.Combine(oldSnapDir, "channel_index.ndjson"),
                    PlaylistPath = oldGuidePath,
                    StatusJsonPath = oldGuidePath,
                });

                await setup.SaveChangesAsync();
            }

            await using var db = fixture.CreateDbContext();
            // The first build must use the disk cache only. The second build deletes that cache
            // and uses this response, modelling an EPG source added after the last full refresh.
            var builder = CreateBuilder(db, HttpStatusCode.OK, cachedXmltv, tempDir);

            await builder.BuildOnlyAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var active = await verify.Snapshots
                .Where(x => x.ProfileId == "profile-1" && x.Status == "active")
                .OrderByDescending(x => x.CreatedUtc)
                .FirstAsync();

            var guide = await File.ReadAllTextAsync(active.XmltvPath);
            Assert.IsTrue(
                guide.Contains("Morning News"),
                "build-only must recompile EPG from cached sources so selected channels receive guide data.");
            Assert.IsFalse(guide.Contains("Old programme"));
            CollectionAssert.AreEquivalent(
                new[] { providerChannelId, "ch-auto" },
                await verify.EpgChannelMappings.Select(x => x.ProviderChannelId).ToArrayAsync(),
                "A build matches guide channels for its lineup only.");
            var source = await verify.EpgSources.SingleAsync(x => x.EpgSourceId == epgSourceId);
            Assert.AreEqual(lastEpgSuccessUtc, source.LastSuccessUtc, "A build-only guide compile must not update EPG source freshness.");
            Assert.AreEqual(0, await verify.EpgFetchRuns.CountAsync(), "A build-only guide compile must not create EPG fetch history.");

            File.Delete(Path.Combine(epgCacheDir, $"{epgSourceId}.xml"));

            await builder.BuildOnlyAsync(CancellationToken.None);

            await using var fetchedVerify = fixture.CreateDbContext();
            var fetchedSource = await fetchedVerify.EpgSources.SingleAsync(x => x.EpgSourceId == epgSourceId);
            Assert.AreNotEqual(lastEpgSuccessUtc, fetchedSource.LastSuccessUtc,
                "A build-only publish must fetch an EPG source once when no cache payload exists.");
            Assert.AreEqual(1, await fetchedVerify.EpgFetchRuns.CountAsync(),
                "Fetching a cache-missing EPG source must record its normal fetch history.");
            Assert.IsTrue(File.Exists(Path.Combine(epgCacheDir, $"{epgSourceId}.xml")),
                "The first build-only fetch must populate the source cache for future cache-only builds.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // EPG evidence: only real upstream checks are health evidence
    // -------------------------------------------------------------------------

    [TestMethod]
    public async Task RunAsync_CadenceReusedEpgCache_DoesNotRenewEvidenceOrPublishRecovery()
    {
        await using var fixture = await CreateFixtureAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var lastSuccess = DateTime.UtcNow.AddHours(-2);
        var lastFailure = DateTime.UtcNow.AddHours(-1);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "epg-cache"));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "epg-cache", "src-1.xml"), "<tv></tv>");
            await SeedEpgScenarioAsync(fixture, ("src-1", "provider-1", lastSuccess, lastFailure, null, 24));

            var handler = new EpgEvidenceHandler(HttpStatusCode.OK);
            var events = new CapturingEventService();
            for (var i = 0; i < 2; i++)
            {
                await using var db = fixture.CreateDbContext();
                await CreateBuilder(db, HttpStatusCode.OK, "", tempDir, events, handler).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var source = await verify.EpgSources.SingleAsync();
            Assert.AreEqual(0, handler.XmltvRequests, "A fresh cadence window must not contact the upstream source.");
            Assert.AreEqual(lastSuccess, source.LastSuccessUtc, "Cache reuse must not renew last success.");
            Assert.AreEqual(lastFailure, source.LastFailureUtc);
            Assert.IsNull(source.LastCheckedUtc, "Cache reuse is not a real check.");
            Assert.AreEqual(0, await verify.EpgFetchRuns.CountAsync(), "Cache reuse must not create fetch history.");
            Assert.IsFalse(events.Published.Any(e => e.EventType == SystemEventTypes.EpgBackOnline),
                "Cache reuse must not publish a recovery.");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task RunAsync_ElapsedCadence_PerformsRealCheckEvenWhenRefreshesAreFrequent()
    {
        await using var fixture = await CreateFixtureAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "epg-cache"));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "epg-cache", "src-1.xml"), "<tv></tv>");
            await SeedEpgScenarioAsync(fixture, ("src-1", "provider-1", DateTime.UtcNow.AddHours(-25), null, null, 24));

            var handler = new EpgEvidenceHandler(HttpStatusCode.OK);
            for (var i = 0; i < 3; i++)
            {
                await using var db = fixture.CreateDbContext();
                await CreateBuilder(db, HttpStatusCode.OK, "", tempDir, handler: handler).RunAsync(CancellationToken.None);
            }

            await using var verify = fixture.CreateDbContext();
            var source = await verify.EpgSources.SingleAsync();
            Assert.AreEqual(1, handler.XmltvRequests, "Only the first run is past cadence; later runs reuse the cache.");
            Assert.IsNotNull(source.LastCheckedUtc);
            Assert.AreEqual("ok", source.LastCheckStatus);
            Assert.AreEqual(1, await verify.EpgFetchRuns.CountAsync());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task RunAsync_Genuine304_RecordsRealCheckEvenWhenCachedProgrammesAreExpired()
    {
        await using var fixture = await CreateFixtureAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            Directory.CreateDirectory(Path.Combine(tempDir, "epg-cache"));
            await File.WriteAllTextAsync(Path.Combine(tempDir, "epg-cache", "src-1.xml"),
                "<tv><channel id=\"old\"><display-name>Old</display-name></channel>" +
                "<programme start=\"20200101000000 +0000\" stop=\"20200101010000 +0000\" channel=\"old\"><title>Expired</title></programme></tv>");
            await SeedEpgScenarioAsync(fixture, ("src-1", "provider-1", DateTime.UtcNow.AddHours(-30), null, "\"v1\"", 24));

            var handler = new EpgEvidenceHandler(HttpStatusCode.NotModified);
            await using var db = fixture.CreateDbContext();
            var builder = CreateBuilder(db, HttpStatusCode.OK, "", tempDir, handler: handler);

            await builder.RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var source = await verify.EpgSources.SingleAsync();
            Assert.AreEqual(1, handler.XmltvRequests);
            Assert.IsNotNull(source.LastCheckedUtc, "A real 304 renews check evidence even though the cached guide is stale.");
            Assert.AreEqual("not_modified", source.LastCheckStatus);
            var run = await verify.EpgFetchRuns.SingleAsync();
            Assert.AreEqual("not_modified", run.Status);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task RunAsync_TwoSourcesUnderOneProvider_FailAndRecoverIndependently()
    {
        await using var fixture = await CreateFixtureAsync();
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await SeedEpgScenarioAsync(
                fixture,
                ("src-a", "provider-1", null, null, null, null),
                ("src-b", "provider-1", null, null, null, null));

            var handler = new EpgEvidenceHandler(HttpStatusCode.OK) { FailingPathSuffix = "/xmltv-a.xml" };
            await using var db = fixture.CreateDbContext();
            var events = new CapturingEventService();
            var builder = CreateBuilder(db, HttpStatusCode.OK, "", tempDir, events, handler);
            await builder.RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var a = await verify.EpgSources.SingleAsync(x => x.EpgSourceId == "src-a");
            var b = await verify.EpgSources.SingleAsync(x => x.EpgSourceId == "src-b");
            Assert.IsNotNull(a.LastFailureUtc);
            Assert.AreEqual("fail", a.LastCheckStatus);
            Assert.IsNull(b.LastFailureUtc);
            Assert.AreEqual("ok", b.LastCheckStatus);

            var failures = events.Published.Where(e => e.EventType == SystemEventTypes.EpgFetchFailed).ToList();
            Assert.HasCount(1, failures);
            Assert.AreEqual("src-a", failures[0].EpgSourceId, "The failure belongs to the failing source, not the provider.");
            Assert.IsFalse(events.Published.Any(e => e.EventType == SystemEventTypes.EpgBackOnline && e.EpgSourceId == "src-a"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task EpgSourceOutcomeRecorder_StandaloneSource_RecordsFailureWithSourceIdentity()
    {
        await using var fixture = await CreateFixtureAsync();
        await using (var setup = fixture.CreateDbContext())
        {
            setup.EpgSources.Add(new EpgSource
            {
                EpgSourceId = "standalone",
                ProviderId = null,
                Name = "Standalone guide",
                Kind = "xmltv_url",
                UrlOrPath = "http://example.com/guide.xml",
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            });
            await setup.SaveChangesAsync();
        }

        var events = new CapturingEventService();
        await using var db = fixture.CreateDbContext();
        var recorder = new M3Undle.Web.Application.Epg.EpgSourceOutcomeRecorder(
            db, new M3Undle.Web.Application.Notifications.NotificationOccurrenceWriter(db, TimeProvider.System),
            NotificationTestFactories.Facts(db), events, TimeProvider.System,
            NullLogger<M3Undle.Web.Application.Epg.EpgSourceOutcomeRecorder>.Instance);
        var source = await db.EpgSources.AsNoTracking().SingleAsync();
        var failed = new M3Undle.Web.Application.Epg.EpgSourceFetcher.FetchResult(null, "fail", 0, null, null, "boom");

        await recorder.RecordAsync(source, failed, M3Undle.Core.Epg.EpgCatalogue.Empty("standalone"), DateTime.UtcNow, CancellationToken.None);

        await using var verify = fixture.CreateDbContext();
        Assert.IsNotNull((await verify.EpgSources.SingleAsync()).LastFailureUtc);
        var published = events.Published.Single();
        Assert.AreEqual(SystemEventTypes.EpgFetchFailed, published.EventType);
        Assert.AreEqual("standalone", published.EpgSourceId);
        Assert.IsNull(published.ProviderId);
    }

    private static async Task SeedEpgScenarioAsync(
        TestFixture fixture,
        params (string Id, string ProviderId, DateTime? LastSuccess, DateTime? LastFailure, string? ETag, int? IntervalHours)[] sources)
    {
        await using var setup = fixture.CreateDbContext();
        setup.Profiles.Add(NewProfile("profile-1"));
        setup.Providers.Add(NewProvider("provider-1"));
        setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
        var priority = 10;
        foreach (var s in sources)
        {
            setup.EpgSources.Add(new EpgSource
            {
                EpgSourceId = s.Id,
                ProviderId = s.ProviderId,
                Name = s.Id,
                Kind = "xmltv_url",
                UrlOrPath = s.Id == "src-a" ? "http://example.com/xmltv-a.xml" : "http://example.com/xmltv.xml",
                Priority = priority++,
                Enabled = true,
                LastSuccessUtc = s.LastSuccess,
                LastFailureUtc = s.LastFailure,
                ETag = s.ETag,
                RefreshIntervalHours = s.IntervalHours,
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
            });
        }
        await setup.SaveChangesAsync();
    }

    private sealed record CapturedEvent(string EventType, string? ProviderId, string? EpgSourceId);

    private sealed class CapturingEventService : IEventService
    {
        private readonly List<CapturedEvent> _published = [];
        public IReadOnlyList<CapturedEvent> Published { get { lock (_published) return [.. _published]; } }

        public Task PublishAsync(SystemEventSeverity severity, string eventType, string title, string? detail = null, string? providerId = null, string? integrationId = null, string? epgSourceId = null)
        {
            lock (_published) _published.Add(new CapturedEvent(eventType, providerId, epgSourceId));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SystemEvent>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SystemEvent>>([]);
        public Task<int> GetCountAsync(CancellationToken ct = default) => Task.FromResult(0);
        public Task<SystemEventSummary> GetSummaryAsync(CancellationToken ct = default) => Task.FromResult(new SystemEventSummary(0, null));
        public Task DismissAsync(string eventId, CancellationToken ct = default) => Task.CompletedTask;
        public Task DismissAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task CleanupOldEventsAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<bool> HasEventAsync(string eventType, string? providerId = null, string? integrationId = null, CancellationToken ct = default, string? epgSourceId = null)
        {
            lock (_published)
                return Task.FromResult(_published.Any(e => e.EventType == eventType && (epgSourceId is null || e.EpgSourceId == epgSourceId)));
        }

        public Task<int> GetRetentionDaysAsync(CancellationToken ct = default) => Task.FromResult(SystemEventSettings.DefaultRetentionDays);
        public Task SetRetentionDaysAsync(int days, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class EpgEvidenceHandler(HttpStatusCode xmltvStatus) : HttpMessageHandler
    {
        private int _xmltvRequests;
        public int XmltvRequests => _xmltvRequests;
        public string? FailingPathSuffix { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;

            if (path.EndsWith("/playlist.m3u", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleM3u) });

            Interlocked.Increment(ref _xmltvRequests);
            if (FailingPathSuffix is not null && path.EndsWith(FailingPathSuffix, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));

            return Task.FromResult(new HttpResponseMessage(xmltvStatus)
            {
                Content = new StringContent("<?xml version=\"1.0\" encoding=\"utf-8\"?><tv></tv>"),
            });
        }
    }

    // -------------------------------------------------------------------------
    // Notification producers staged by the builder
    // -------------------------------------------------------------------------

    private static string News(int count) =>
        "#EXTM3U\n" + string.Concat(Enumerable.Range(1, count).Select(i =>
            $"#EXTINF:-1 tvg-id=\"a{i}\" tvg-name=\"A{i}\" group-title=\"News\",A{i}\nhttp://example.com/stream/a{i}\n"));

    [TestMethod]
    public async Task ProviderFetchOutcomes_AreStagedWithTheFetchRunCommit_AsClassesNotProviderText()
    {
        await using var fixture = await CreateFixtureAsync();
        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.InternalServerError, "secret upstream body http://user:pass@host", tempDir).RunAsync(CancellationToken.None);
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, SampleM3u, tempDir).RunAsync(CancellationToken.None);

            await using var verify = fixture.CreateDbContext();
            var observations = await verify.NotificationConditionObservations
                .Where(o => o.EvidenceKey == "provider.fetch").OrderBy(o => o.ObservationId).ToListAsync();
            Assert.HasCount(2, observations);
            Assert.AreEqual("failed", observations[0].Outcome);
            Assert.AreEqual("provider-1", observations[0].SubjectId);
            Assert.IsNotNull(observations[0].SafeDetail);
            Assert.DoesNotContain("secret", observations[0].SafeDetail!);
            Assert.AreEqual("ok", observations[1].Outcome);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task BreakingLineupChange_IsCapturedOncePerPublication_InTheSameCommit_AndOnlyWhenRouted()
    {
        await using var fixture = await CreateFixtureAsync();
        await using (var setup = fixture.CreateDbContext())
        {
            setup.Profiles.Add(NewProfile("profile-1"));
            setup.Providers.Add(NewProvider("provider-1"));
            setup.ProfileProviders.Add(NewProfileProvider("provider-1", "profile-1"));
            // An included group, so every channel the provider lists is published (the lineup, not the review queue, changes).
            setup.ProviderGroups.Add(new ProviderGroup
            {
                ProviderGroupId = "grp-news", ProviderId = "provider-1", RawName = "News", Active = true,
                FirstSeenUtc = DateTime.UtcNow, LastSeenUtc = DateTime.UtcNow,
            });
            setup.ProfileGroupFilters.Add(new ProfileGroupFilter
            {
                ProfileGroupFilterId = "pgf-news", ProfileId = "profile-1", ProviderGroupId = "grp-news", Decision = "include",
                ChannelMode = "all", TrackingPolicy = "review", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
            });
            await setup.SaveChangesAsync();
        }

        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        try
        {
            // Rows Off: a breaking change leaves nothing behind.
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, News(5), tempDir).RunAsync(CancellationToken.None);
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, News(1), tempDir).RunAsync(CancellationToken.None);
            await using (var verify = fixture.CreateDbContext())
            {
                Assert.AreEqual("breaking", (await verify.Snapshots.OrderByDescending(s => s.CreatedUtc).FirstAsync()).ChangeClass, "Sanity: the scenario really is breaking.");
                Assert.AreEqual(0, await verify.NotificationOccurrences.CountAsync(), "Off captures nothing.");
            }

            await using (var db = fixture.CreateDbContext())
                await NotificationPolicyHelper.EnableAsync(db, "lineup.breaking_change");

            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, News(5), tempDir).RunAsync(CancellationToken.None);
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, News(1), tempDir).RunAsync(CancellationToken.None);
            await using (var db = fixture.CreateDbContext())
                await CreateBuilder(db, HttpStatusCode.OK, News(1), tempDir).RunAsync(CancellationToken.None); // unchanged

            await using var final = fixture.CreateDbContext();
            // Growing 1 -> 5 and shrinking 5 -> 1 are both breaking; the unchanged refresh publishes nothing and so announces nothing.
            var breakingAfterEnable = await final.Snapshots
                .Where(s => s.ChangeClass == "breaking").OrderByDescending(s => s.CreatedUtc).Take(2).ToListAsync();
            var occurrences = await final.NotificationOccurrences.Where(o => o.NotificationKey == "lineup.breaking_change").ToListAsync();
            Assert.HasCount(2, occurrences, "One occurrence per breaking publication; the unchanged refresh adds nothing.");
            CollectionAssert.AreEquivalent(
                breakingAfterEnable.Select(b => $"lineup.breaking_change:{b.SnapshotId}").ToArray(),
                occurrences.Select(o => o.OccurrenceKey).ToArray(),
                "Each is identified by its snapshot, so a retry cannot announce a publication twice.");
            Assert.IsTrue(occurrences.All(o => o.Body.Contains("profile-1") && o.Body.Contains("channels")));
            Assert.IsTrue(occurrences.Any(o => o.Body.Contains("removed")));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Test helpers
    // -------------------------------------------------------------------------

    private const string SampleM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"cnn.us\" tvg-name=\"CNN\" group-title=\"News\",CNN US\n" +
        "http://example.com/stream/cnn\n";

    private const string SampleUpdatedM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"cnn.us\" tvg-name=\"CNN\" group-title=\"News\",CNN US HD\n" +
        "http://example.com/stream/cnn\n";

    private const string SampleNewGroupAndChannelM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"cnn.us\" tvg-name=\"CNN\" group-title=\"News\",CNN US\n" +
        "http://example.com/stream/cnn\n" +
        "#EXTINF:-1 tvg-id=\"cnn.intl\" tvg-name=\"CNN International\" group-title=\"News\",CNN International\n" +
        "http://example.com/stream/cnn-intl\n" +
        "#EXTINF:-1 tvg-id=\"espn.us\" tvg-name=\"ESPN\" group-title=\"Sports\",ESPN\n" +
        "http://example.com/stream/espn\n";

    private const string SampleMixedM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 group-title=\"News\",Live News\n" +
        "http://example.com/live/user/pass/100.ts\n" +
        "#EXTINF:-1 group-title=\"Movies\",Movie One\n" +
        "http://example.com/movie/user/pass/200.mkv\n" +
        "#EXTINF:-1 group-title=\"Series\",Series One\n" +
        "http://example.com/series/user/pass/300.mkv\n";

    // The same category name published as live, VOD and series — the shape that previously
    // collapsed into a single "mixed" group row.
    private const string SampleSameNameAcrossContentTypesM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 group-title=\"Comedy\",Comedy Central\n" +
        "http://example.com/live/user/pass/100.ts\n" +
        "#EXTINF:-1 group-title=\"Comedy\",Funny Movie\n" +
        "http://example.com/movie/user/pass/200.mkv\n" +
        "#EXTINF:-1 group-title=\"Comedy\",Funny Show — S01E01\n" +
        "http://example.com/series/user/pass/300.mkv\n";

    private const string SampleDuplicateVodTvgIdM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"movie.same\" group-title=\"Movies\",Movie One\n" +
        "http://example.com/movie/user/pass/200.mkv\n" +
        "#EXTINF:-1 tvg-id=\"movie.same\" group-title=\"Movies\",Movie Two\n" +
        "http://example.com/movie/user/pass/201.mkv\n";

    private const string SampleDuplicateLiveRowsM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"fox.ny\" group-title=\"USA FOX\",NY - NEW YORK\n" +
        "http://example.com/live/user/pass/900.ts\n" +
        "#EXTINF:-1 tvg-id=\"fox.ny\" group-title=\"USA FOX\",NY - NEW YORK\n" +
        "http://example.com/live/user/pass/900.ts\n";

    private const string SampleSameLiveChannelDifferentGroupsM3u =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"ny.shared\" group-title=\"USA FOX\",NY - NEW YORK\n" +
        "http://example.com/live/user/pass/901.ts\n" +
        "#EXTINF:-1 tvg-id=\"ny.shared\" group-title=\"USA ABC\",NY - NEW YORK\n" +
        "http://example.com/live/user/pass/901.ts\n";

    internal static SnapshotBuilder CreateBuilder(
        ApplicationDbContext db,
        HttpStatusCode statusCode,
        string content,
        string tempDir,
        IEventService? eventService = null,
        HttpMessageHandler? handler = null,
        SnapshotOptions? snapshotOptions = null,
        TimeProvider? timeProvider = null)
    {
        var effectiveHandler = handler ?? new FakeHttpMessageHandler(statusCode, content);
        var factory = new FakeHttpClientFactory(effectiveHandler);
        var envSvc = new EnvironmentVariableService(NullLogger<EnvironmentVariableService>.Instance);
        var encryption = new SecretEncryptionService(envSvc);
        var activityTracker = new RefreshActivityTracker();
        var xtreamServices = new ServiceCollection();
        xtreamServices.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(db.Database.GetDbConnection()));
        var xtreamSp = xtreamServices.BuildServiceProvider();
        var xtreamClient = new XtreamLineupClient(
            factory,
            xtreamSp.GetRequiredService<IServiceScopeFactory>(),
            encryption,
            activityTracker,
            new NullSeriesExpansionQueue(),
            NullLogger<XtreamLineupClient>.Instance);
        var fetcher = new ProviderFetcher(
            factory,
            new PlaylistParser(),
            envSvc,
            encryption,
            xtreamClient,
            activityTracker,
            NullLogger<ProviderFetcher>.Instance);
        var env = new FakeWebHostEnvironment(tempDir);
        var runtimePaths = new RuntimePaths(
            DataDirectory: tempDir,
            DatabasePath: Path.Combine(tempDir, "m3undle.db"),
            DatabaseConnectionString: $"Data Source={Path.Combine(tempDir, "m3undle.db")}",
            LogDirectory: tempDir,
            SnapshotDirectory: tempDir);
        var xmltvParser = new M3Undle.Core.Epg.XmltvParser();
        var epgSourceFetcher = new M3Undle.Web.Application.Epg.EpgSourceFetcher(
            factory,
            fetcher,
            envSvc,
            NullLogger<M3Undle.Web.Application.Epg.EpgSourceFetcher>.Instance);
        var epgChannelMapper = new M3Undle.Web.Application.Epg.EpgChannelMapper(
            db,
            NullLogger<M3Undle.Web.Application.Epg.EpgChannelMapper>.Instance);
        var epgCompiler = new M3Undle.Web.Application.Epg.EpgCompiler(
            NullLogger<M3Undle.Web.Application.Epg.EpgCompiler>.Instance);
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(db.Database.GetDbConnection()));
        var sp = services.BuildServiceProvider();
        var scopeFactory = sp.GetRequiredService<IServiceScopeFactory>();
        var customGroupService = new CustomGroupPageService(scopeFactory, new AppEventBus());
        var refreshScheduleService = new M3Undle.Web.Tests.Stubs.NullRefreshScheduleService();
        var epgOutcomeRecorder = new M3Undle.Web.Application.Epg.EpgSourceOutcomeRecorder(
            db,
            new M3Undle.Web.Application.Notifications.NotificationOccurrenceWriter(db, TimeProvider.System),
            new M3Undle.Web.Application.Notifications.EpgCoverageFacts(
                db, new M3Undle.Web.Application.Notifications.NotificationRuntimeState(), xmltvParser, runtimePaths,
                TimeProvider.System, NullLogger<M3Undle.Web.Application.Notifications.EpgCoverageFacts>.Instance),
            eventService ?? new NullEventService(),
            TimeProvider.System,
            NullLogger<M3Undle.Web.Application.Epg.EpgSourceOutcomeRecorder>.Instance);
        return new SnapshotBuilder(
            db, fetcher, epgSourceFetcher, epgOutcomeRecorder, new M3Undle.Web.Application.Notifications.NotificationOccurrenceWriter(db, TimeProvider.System), epgChannelMapper, epgCompiler, xmltvParser,
            runtimePaths, env, Options.Create(snapshotOptions ?? new SnapshotOptions()), customGroupService,
            refreshScheduleService, eventService ?? new NullEventService(), timeProvider ?? TimeProvider.System, NullLogger<SnapshotBuilder>.Instance);
    }

    internal static async Task<TestFixture> CreateFixtureAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        var fixture = new TestFixture(connection, options);
        await using var db = fixture.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON;");
        return fixture;
    }

    internal static Profile NewProfile(string id) => new()
    {
        ProfileId = id,
        Name = id,
        Enabled = true,
        OutputName = id,
        MergeMode = "single",
        CreatedUtc = DateTime.UtcNow,
        UpdatedUtc = DateTime.UtcNow,
    };

    internal static Provider NewProvider(string id) => new()
    {
        ProviderId = id,
        Name = id,
        Enabled = true,
        PlaylistUrl = "http://example.com/playlist.m3u",
        XmltvUrl = "http://example.com/xmltv.xml",
        TimeoutSeconds = 20,
        CreatedUtc = DateTime.UtcNow,
        UpdatedUtc = DateTime.UtcNow,
    };

    internal static ProfileProvider NewProfileProvider(string providerId, string profileId) => new()
    {
        ProviderId = providerId,
        ProfileId = profileId,
        Priority = 1,
        Enabled = true,
    };

    internal static FetchRun NewFetchRun(string id, string providerId) => new()
    {
        FetchRunId = id,
        ProviderId = providerId,
        StartedUtc = DateTime.UtcNow,
        Status = "ok",
    };

    private static ParsedProviderChannel NewChannel(string displayName, string? groupTitle) => new()
    {
        DisplayName = displayName,
        StreamUrl = $"http://example.com/stream/{displayName.ToLowerInvariant().Replace(" ", "-")}",
        GroupTitle = groupTitle,
    };

    internal sealed class TestFixture(SqliteConnection connection, DbContextOptions<ApplicationDbContext> options) : IAsyncDisposable
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class ThrowingEventService : IEventService
    {
        public Task PublishAsync(SystemEventSeverity severity, string eventType, string title, string? detail = null, string? providerId = null, string? integrationId = null, string? epgSourceId = null)
            => throw new InvalidOperationException("event store unavailable");

        public Task<IReadOnlyList<SystemEvent>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SystemEvent>>([]);

        public Task<int> GetCountAsync(CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<SystemEventSummary> GetSummaryAsync(CancellationToken ct = default)
            => Task.FromResult(new SystemEventSummary(0, null));

        public Task DismissAsync(string eventId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task DismissAllAsync(CancellationToken ct = default)
            => Task.CompletedTask;

        public Task CleanupOldEventsAsync(CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<bool> HasEventAsync(string eventType, string? providerId = null, string? integrationId = null, CancellationToken ct = default, string? epgSourceId = null)
            => Task.FromResult(false);

        public Task<int> GetRetentionDaysAsync(CancellationToken ct = default)
            => Task.FromResult(SystemEventSettings.DefaultRetentionDays);

        public Task SetRetentionDaysAsync(int days, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class RecoveryTrackingEventService : IEventService
    {
        private bool _hasBackOnline;

        public int ProviderBackOnlinePublishCount { get; private set; }

        public Task PublishAsync(SystemEventSeverity severity, string eventType, string title, string? detail = null, string? providerId = null, string? integrationId = null, string? epgSourceId = null)
        {
            if (eventType == SystemEventTypes.ProviderBackOnline)
            {
                _hasBackOnline = true;
                ProviderBackOnlinePublishCount++;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SystemEvent>> GetAllAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SystemEvent>>([]);

        public Task<int> GetCountAsync(CancellationToken ct = default)
            => Task.FromResult(0);

        public Task<SystemEventSummary> GetSummaryAsync(CancellationToken ct = default)
            => Task.FromResult(new SystemEventSummary(0, null));

        public Task DismissAsync(string eventId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task DismissAllAsync(CancellationToken ct = default)
            => Task.CompletedTask;

        public Task CleanupOldEventsAsync(CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<bool> HasEventAsync(string eventType, string? providerId = null, string? integrationId = null, CancellationToken ct = default, string? epgSourceId = null)
            => Task.FromResult(eventType switch
            {
                SystemEventTypes.ProviderFetchFailed => true,
                SystemEventTypes.ProviderBackOnline => _hasBackOnline,
                _ => false,
            });

        public Task<int> GetRetentionDaysAsync(CancellationToken ct = default)
            => Task.FromResult(SystemEventSettings.DefaultRetentionDays);

        public Task SetRetentionDaysAsync(int days, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeHttpMessageHandler(HttpStatusCode statusCode, string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content),
            });
        }
    }

    private sealed class TrackingHttpMessageHandler : HttpMessageHandler
    {
        public List<string> PlaylistRequestHosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (request.RequestUri?.AbsolutePath.EndsWith("/playlist.m3u", StringComparison.OrdinalIgnoreCase) == true)
                PlaylistRequestHosts.Add(request.RequestUri.Host);

            var content = request.RequestUri?.AbsolutePath.EndsWith("/xmltv.xml", StringComparison.OrdinalIgnoreCase) == true
                ? "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv></tv>"
                : request.RequestUri?.AbsolutePath.EndsWith("/playlist.m3u", StringComparison.OrdinalIgnoreCase) == true
                    ? SampleM3u
                    : "{}";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(content),
            });
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakeWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = null!;
        public string ApplicationName { get; set; } = "test";
        public string EnvironmentName { get; set; } = "test";
    }
}
