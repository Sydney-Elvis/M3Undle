using System.Net;
using M3Undle.Web.Application;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Fixtures = M3Undle.Web.Tests.Snapshots.SnapshotHandlingTests;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class PublishedChannelIdentityTests
{
    private const string Playlist =
        "#EXTM3U\n" +
        "#EXTINF:-1 tvg-id=\"one.example\" group-title=\"News\",Channel One\n" +
        "http://example.invalid/live/alice/s3cret/1.ts\n" +
        "#EXTINF:-1 tvg-id=\"two.example\" group-title=\"News\",Channel Two\n" +
        "http://example.invalid/live/alice/s3cret/2.ts\n";

    [TestMethod]
    public async Task Publish_StoresOneKeyPerLiveChannel_AndPutsTheChannelIdInTheIndex()
    {
        await using var test = await LineupTest.CreateAsync();

        var entries = await test.PublishAsync(Playlist);

        Assert.HasCount(2, entries);
        await using var db = test.Fixture.CreateDbContext();
        var stored = await db.StreamKeys.Include(x => x.Channel).ToListAsync();
        CollectionAssert.AreEquivalent(entries.Select(x => x.StreamKey).ToList(), stored.Select(x => x.Value).ToList());
        CollectionAssert.AreEquivalent(entries.Select(x => x.ChannelId).ToList(), stored.Select(x => (string?)x.ChannelId).ToList());
    }

    [TestMethod]
    public async Task Publish_AfterUrlCredentialsAndNameChanges_KeepsEveryKey()
    {
        await using var test = await LineupTest.CreateAsync();
        var before = await test.PublishAsync(Playlist);

        // The output group is renamed here in M3Undle; the provider moves and renames a channel.
        await using (var db = test.Fixture.CreateDbContext())
            await db.ProfileGroupFilters.ExecuteUpdateAsync(s => s.SetProperty(x => x.OutputName, "World News"));

        await test.PublishAsync(Playlist
            .Replace("example.invalid/live/alice/s3cret", "moved.example.invalid/live/bob/other")
            .Replace(",Channel One", ",Channel One HD"));
        var after = await test.BuildAsync();

        CollectionAssert.AreEqual(Keys(before), Keys(after));
        Assert.IsTrue(after.All(x => x.StreamUrl.Contains("moved.example.invalid") && x.GroupTitle == "World News"));
        Assert.AreEqual("Channel One HD", after.Single(x => x.DisplayName != "Channel Two").DisplayName);
    }

    [TestMethod]
    public async Task Publish_WithSnapshotButNoStoredKeys_AdoptsThePublishedKeys()
    {
        await using var test = await LineupTest.CreateAsync();
        var before = await test.PublishAsync(Playlist);

        // As after an upgrade: a published lineup exists, but nothing has been stored for it.
        await using (var db = test.Fixture.CreateDbContext())
        {
            await db.CanonicalChannels.ExecuteDeleteAsync();
            await db.ProviderChannels.ExecuteUpdateAsync(s => s.SetProperty(
                x => x.StreamUrl, x => x.StreamUrl.Replace("alice", "carol")));
        }

        await test.BuildAsync();

        await using var verify = test.Fixture.CreateDbContext();
        CollectionAssert.AreEquivalent(Keys(before), await verify.StreamKeys.Select(x => x.Value).ToListAsync());
    }

    [TestMethod]
    public async Task Publish_CustomGroupNamedLikeItsProviderGroup_KeepsSharingOneKey()
    {
        await using var test = await LineupTest.CreateAsync();
        await test.PublishAsync(Playlist);

        await using (var db = test.Fixture.CreateDbContext())
        {
            var channelId = await db.ProviderChannels.Where(x => x.DisplayName == "Channel One")
                .Select(x => x.ProviderChannelId).SingleAsync();
            db.ProfileCustomGroups.Add(new ProfileCustomGroup
            {
                CustomGroupId = "custom-1",
                ProfileId = "profile-1",
                Name = "News",
                Decision = "include",
                ChannelMode = "all",
                TrackingPolicy = "review",
                CreatedUtc = DateTime.UtcNow,
                UpdatedUtc = DateTime.UtcNow,
                Channels =
                {
                    new ProfileCustomGroupChannel
                    {
                        CustomGroupId = "custom-1",
                        ProviderChannelId = channelId,
                        State = "included",
                        CreatedUtc = DateTime.UtcNow,
                        UpdatedUtc = DateTime.UtcNow,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var entries = await test.BuildAsync();

        var copies = entries.Where(x => x.DisplayName == "Channel One").ToList();
        Assert.HasCount(2, copies);
        Assert.AreEqual(copies[0].StreamKey, copies[1].StreamKey);
        Assert.AreEqual(copies[0].ChannelId, copies[1].ChannelId);
    }

    [TestMethod]
    public async Task Publish_AfterAProviderChannelIsPurged_RemovesItsStoredIdentity()
    {
        await using var test = await LineupTest.CreateAsync();
        await test.PublishAsync(Playlist);

        await using (var db = test.Fixture.CreateDbContext())
            await db.ProviderChannels.Where(x => x.DisplayName == "Channel Two").ExecuteDeleteAsync();

        await test.BuildAsync();

        await using var verify = test.Fixture.CreateDbContext();
        Assert.AreEqual("Channel One", (await verify.CanonicalChannels.SingleAsync()).DisplayName);
        Assert.AreEqual(1, await verify.StreamKeys.CountAsync());
    }

    private static List<string> Keys(IEnumerable<ChannelIndexEntry> entries) =>
        entries.OrderBy(x => x.DisplayName, StringComparer.Ordinal).Select(x => x.StreamKey).ToList();

    private sealed class LineupTest(Fixtures.TestFixture fixture, string directory) : IAsyncDisposable
    {
        public Fixtures.TestFixture Fixture { get; } = fixture;

        public static async Task<LineupTest> CreateAsync()
        {
            var fixture = await Fixtures.CreateFixtureAsync();
            await using var db = fixture.CreateDbContext();
            db.Profiles.Add(Fixtures.NewProfile("profile-1"));
            db.Providers.Add(Fixtures.NewProvider("provider-1"));
            db.ProfileProviders.Add(Fixtures.NewProfileProvider("provider-1", "profile-1"));
            await db.SaveChangesAsync();
            return new LineupTest(fixture, Directory.CreateTempSubdirectory().FullName);
        }

        /// <summary>Refreshes from <paramref name="playlist"/>, includes the group, and publishes it.</summary>
        public async Task<List<ChannelIndexEntry>> PublishAsync(string playlist)
        {
            await using (var db = Fixture.CreateDbContext())
                await Fixtures.CreateBuilder(db, HttpStatusCode.OK, playlist, directory).RunAsync(CancellationToken.None);

            await using (var db = Fixture.CreateDbContext())
            {
                await db.ProfileGroupFilters
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.Decision, "include")
                        .SetProperty(x => x.ChannelMode, "all"));
            }

            return await BuildAsync();
        }

        public async Task<List<ChannelIndexEntry>> BuildAsync()
        {
            await using (var db = Fixture.CreateDbContext())
                await Fixtures.CreateBuilder(db, HttpStatusCode.OK, "", directory).BuildOnlyAsync(CancellationToken.None);

            await using var verify = Fixture.CreateDbContext();
            var path = (await verify.Snapshots.SingleAsync(x => x.Status == "active")).ChannelIndexPath;
            var entries = new List<ChannelIndexEntry>();
            await foreach (var entry in ChannelIndexStore.StreamAllAsync(path, CancellationToken.None))
                entries.Add(entry);
            return entries;
        }

        public async ValueTask DisposeAsync()
        {
            await Fixture.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}
