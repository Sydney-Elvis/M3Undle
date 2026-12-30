using System.Net;
using M3Undle.Web.Application;
using M3Undle.Web.Application.Epg;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Fixtures = M3Undle.Web.Tests.Snapshots.SnapshotHandlingTests;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class CombinedLineupTests
{
    internal static string Live(string group, string name, string host, int id) =>
        $"#EXTINF:-1 tvg-id=\"{name}.example\" group-title=\"{group}\",{name}\nhttp://{host}.example.invalid/live/alice/s3cret/{id}.ts\n";

    internal static readonly string PrimaryPlaylist = "#EXTM3U\n" + Live("Sports", "Alpha", "a", 1) + Live("Sports", "Charlie", "a", 2);
    internal static readonly string BackupPlaylist = "#EXTM3U\n" + Live("Sports", "Bravo", "b", 1);

    [TestMethod]
    public async Task BindingASecondProvider_PublishesBoth_WithoutMovingTheFirst()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, backup: null);
        await test.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        var alone = await test.BuildAsync();

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await test.IncludeGroupsAsync("provider-b", autoNumberFrom: 100);
        var combined = await test.BuildAsync();

        CollectionAssert.AreEqual(new[] { "Alpha", "Charlie", "Bravo" }, combined.Select(x => x.DisplayName).ToArray());
        CollectionAssert.AreEqual(
            alone.Select(x => (x.StreamKey, x.TvgChno)).ToArray(),
            combined.Where(x => x.ProviderId == "provider-a").Select(x => (x.StreamKey, x.TvgChno)).ToArray());
        Assert.AreEqual(102, combined.Single(x => x.DisplayName == "Bravo").TvgChno, "The second provider takes what the first left free.");
    }

    [TestMethod]
    public async Task ProviderWithNoIncludedGroups_DoesNotChangeTheLineup()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, backup: null);
        await test.IncludeGroupsAsync("provider-a");
        var before = await test.BuildAsync();

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);

        CollectionAssert.AreEqual(before.ToArray(), (await test.BuildAsync()).ToArray());
    }

    [TestMethod]
    public async Task FailedRefreshOfOneProvider_KeepsItsChannels()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.PublishBothAsync();

        await test.RefreshAsync(PrimaryPlaylist + Live("Sports", "Delta", "a", 3), backup: null);
        var lineup = await test.ReadLineupAsync();

        CollectionAssert.AreEquivalent(new[] { "Alpha", "Charlie", "Delta", "Bravo" }, lineup.Select(x => x.DisplayName).ToArray());
    }

    [TestMethod]
    public async Task AnUnexpectedlyEmptyLineup_IsNotPublished()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.PublishBothAsync();
        var before = await test.ReadLineupAsync();

        await using (var db = test.Fixture.CreateDbContext())
            await db.ProviderChannels.ExecuteUpdateAsync(s => s.SetProperty(x => x.Active, false));

        CollectionAssert.AreEqual(before.ToArray(), (await test.BuildAsync()).ToArray());
    }

    [TestMethod]
    [DataRow(false, DisplayName = "disabled")]
    [DataRow(true, DisplayName = "deleted")]
    public async Task PrimaryGone_ChannelKeepsItsIdentity_AndUsesTheBackup(bool delete)
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await test.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        var before = (await test.BuildAsync()).Single(x => x.DisplayName == "Alpha");
        await test.AssignBackupAsync(before.ChannelId!, "Alpha", "Bravo");

        await using (var db = test.Fixture.CreateDbContext())
        {
            if (delete)
            {
                await db.ChannelSources.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
                await db.ProfileGroupFilters.Where(x => x.ProviderGroup.ProviderId == "provider-a").ExecuteDeleteAsync();
                await db.ProviderChannels.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
                await db.ProviderGroups.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
                await db.ProfileProviders.Where(x => x.ProviderId == "provider-a").ExecuteDeleteAsync();
            }
            else
            {
                await db.Providers.Where(x => x.ProviderId == "provider-a")
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false));
            }
        }

        var after = (await test.BuildAsync()).Single();

        Assert.AreEqual(before.StreamKey, after.StreamKey);
        Assert.AreEqual(before.TvgChno, after.TvgChno);
        Assert.AreEqual(before.TvgId, after.TvgId);
        Assert.AreEqual(before.GroupTitle, after.GroupTitle);
        Assert.AreEqual("provider-b", after.ProviderId);
        StringAssert.Contains(after.StreamUrl, "b.example.invalid");
    }

    [TestMethod]
    [DataRow(true, "Fresh from the backup", DisplayName = "backup has a guide")]
    [DataRow(false, "Last published", DisplayName = "backup has no guide")]
    public async Task PrimaryGone_GuideComesFromTheBackup_UnderThePublishedId(bool backupHasGuide, string expected)
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.PublishBothAsync();
        await test.AssignBackupAsync((await test.ReadLineupAsync()).Single(x => x.DisplayName == "Alpha").ChannelId!, "Alpha", "Bravo");

        string publishedId;
        await using (var db = test.Fixture.CreateDbContext())
        {
            // Give the two channels different guide IDs, as two providers would.
            await db.ProviderChannels.Where(x => x.DisplayName == "Bravo").ExecuteUpdateAsync(s => s.SetProperty(x => x.TvgId, "bravo.b"));
            publishedId = "alpha.a";
            await db.CanonicalChannels.Where(x => x.DisplayName == "Alpha").ExecuteUpdateAsync(s => s.SetProperty(x => x.TvgId, publishedId));
            // Only the held channel is published, so nothing else brings the backup's guide in.
            await db.ProfileGroupFilters.Where(x => x.ProviderGroup.ProviderId == "provider-b").ExecuteUpdateAsync(s => s.SetProperty(x => x.Decision, "exclude"));
            await db.Providers.Where(x => x.ProviderId == "provider-a").ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false));
            await File.WriteAllTextAsync((await db.Snapshots.SingleAsync(x => x.Status == "active")).XmltvPath, Guide(publishedId, "Last published"));
            if (backupHasGuide)
                await db.Providers.Where(x => x.ProviderId == "provider-b").ExecuteUpdateAsync(s => s.SetProperty(x => x.XmltvUrl, "http://provider-b.example.invalid/guide.xml"));
        }

        await test.BuildAsync(guide: Guide("bravo.b", "Fresh from the backup"));

        await using var verify = test.Fixture.CreateDbContext();
        var guide = System.Xml.Linq.XDocument.Parse(await File.ReadAllTextAsync((await verify.Snapshots.SingleAsync(x => x.Status == "active")).XmltvPath));
        CollectionAssert.AreEqual(new[] { publishedId }, guide.Descendants("channel").Select(x => x.Attribute("id")!.Value).ToArray());
        CollectionAssert.AreEqual(
            new[] { (publishedId, expected) },
            guide.Descendants("programme").Select(x => (x.Attribute("channel")!.Value, x.Element("title")!.Value)).ToArray());
    }

    [TestMethod]
    public async Task ProfileUpdate_LinksASyncedProviderFromStoredData_AsARefreshWould()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.PublishBothAsync();
        await test.AddProfileAsync("stored", "provider-a", "provider-b");
        await test.AddProfileAsync("fetched", "provider-a", "provider-b");

        var requested = await test.UpdateAsync(RefreshRequest.ForProfiles(["stored"]));
        Assert.IsEmpty(requested, "Both providers are stored, so nothing is downloaded.");
        await using (var db = test.Fixture.CreateDbContext())
            Assert.IsFalse(await db.Snapshots.AnyAsync(x => x.ProfileId == "fetched"), "Only the requested profile is built.");

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);

        await using var verify = test.Fixture.CreateDbContext();
        var choices = (await verify.ProfileGroupFilters.Select(x => new { x.ProfileId, x.ProviderGroup.ProviderId, x.ProviderGroup.RawName, x.Decision, x.ChannelMode, x.IsNew }).ToListAsync())
            .ToLookup(x => x.ProfileId, x => (x.ProviderId, x.RawName, x.Decision, x.ChannelMode, x.IsNew));
        Assert.AreEqual(2, choices["stored"].Count());
        CollectionAssert.AreEquivalent(choices["fetched"].ToArray(), choices["stored"].ToArray());
        Assert.IsFalse(choices["stored"].Any(x => x.IsNew));
    }

    [TestMethod]
    public async Task ProfileUpdate_DownloadsOnlyTheProviderThatIsMissing()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, backup: null);
        await test.AddProfileAsync("profile-2", "provider-a", "provider-b");

        var first = await test.UpdateAsync(RefreshRequest.ForProfiles(["profile-2"]));
        CollectionAssert.AreEqual(new[] { "provider-b.example.invalid" }, first);

        Assert.IsEmpty(await test.UpdateAsync(RefreshRequest.ForProfiles(["profile-2"])), "Its data is stored now.");
    }

    // Channels in a group that every profile excludes are not stored, so a new profile would see it empty.
    [TestMethod]
    public async Task ProfileUpdate_DownloadsAProviderAgain_WhenAGroupItNeedsWasSkipped()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await using (var db = test.Fixture.CreateDbContext())
        {
            await db.ProfileGroupFilters.Where(x => x.ProviderGroup.ProviderId == "provider-b")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Decision, "exclude"));
        }

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        Assert.IsEmpty(await test.UpdateAsync(RefreshRequest.ForProfiles(["profile-1"])), "The profile that excludes the group does not need it.");

        await test.AddProfileAsync("profile-2", "provider-b");
        CollectionAssert.AreEqual(new[] { "provider-b.example.invalid" }, await test.UpdateAsync(RefreshRequest.ForProfiles(["profile-2"])));

        await using var verify = test.Fixture.CreateDbContext();
        Assert.IsTrue((await verify.ProviderChannels.SingleAsync(x => x.DisplayName == "Bravo")).Active);
    }

    private static string Guide(string channelId, string title)
    {
        var start = DateTime.UtcNow.AddHours(-1);
        return $"""
            <tv><channel id="{channelId}"><display-name>{channelId}</display-name></channel>
            <programme channel="{channelId}" start="{start:yyyyMMddHHmmss} +0000" stop="{start.AddHours(48):yyyyMMddHHmmss} +0000"><title>{title}</title></programme></tv>
            """;
    }

    [TestMethod]
    public async Task ProviderOrder_DecidesWhoIsNumberedFirst()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await test.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        await test.IncludeGroupsAsync("provider-b", autoNumberFrom: 100);
        var before = await test.BuildAsync();
        Assert.AreEqual(100, before.Single(x => x.DisplayName == "Alpha").TvgChno);

        await using (var db = test.Fixture.CreateDbContext())
            await db.ProfileProviders.Where(x => x.ProviderId == "provider-a").ExecuteUpdateAsync(s => s.SetProperty(x => x.Priority, 9));
        var after = await test.BuildAsync();

        Assert.AreEqual(100, after.Single(x => x.DisplayName == "Bravo").TvgChno);
        CollectionAssert.AreEquivalent(before.Select(x => (x.DisplayName, x.StreamKey)).ToArray(), after.Select(x => (x.DisplayName, x.StreamKey)).ToArray());
    }

    [TestMethod]
    public async Task BackupInAnExcludedGroup_StaysSynced_AndOutOfTheLineup()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await test.IncludeGroupsAsync("provider-a");
        var alpha = (await test.BuildAsync()).Single(x => x.DisplayName == "Alpha");
        await test.AssignBackupAsync(alpha.ChannelId!, "Alpha", "Bravo");
        await using (var db = test.Fixture.CreateDbContext())
        {
            await db.ProfileGroupFilters.Where(x => x.ProviderGroup.ProviderId == "provider-b")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Decision, "exclude"));
        }

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);

        await using var verify = test.Fixture.CreateDbContext();
        Assert.IsTrue((await verify.ProviderChannels.SingleAsync(x => x.DisplayName == "Bravo")).Active);
        Assert.IsFalse((await test.ReadLineupAsync()).Any(x => x.DisplayName == "Bravo"));
    }

    [TestMethod]
    public async Task PublishedUrl_KeepsItsEnding_WhenTheBackupOrANewProviderUrlTakesOver()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.PublishBothAsync();
        var published = (await test.ReadLineupAsync()).Single(x => x.DisplayName == "Alpha");
        await test.AssignBackupAsync(published.ChannelId!, "Alpha", "Bravo");
        await test.SetProviderEnabledAsync("provider-a", false);

        for (var build = 1; build <= 2; build++)
        {
            var held = (await test.BuildAsync()).Single(x => x.StreamKey == published.StreamKey);
            Assert.AreEqual("http://b.example.invalid/live/alice/s3cret/1.ts", held.StreamUrl);
        }

        await test.SetProviderEnabledAsync("provider-a", true);
        await test.RefreshAsync(PrimaryPlaylist.Replace("/1.ts", "/991.ts"), BackupPlaylist.Replace("/1.ts", "/77.ts"));
        var moved = await test.ReadLineupAsync();

        foreach (var name in new[] { "Alpha", "Bravo" })
        {
            var entry = moved.Single(x => x.DisplayName == name);
            Assert.IsFalse(entry.StreamUrl.EndsWith("/1.ts", StringComparison.Ordinal));
            Assert.AreEqual("1.ts", entry.UrlName);
        }
        Assert.IsNull(moved.Single(x => x.DisplayName == "Charlie").UrlName);
    }

    [TestMethod]
    public async Task ExcludedPrimaryGroup_StaysOutOfTheLineup_EvenWithABackup()
    {
        await using var test = await TwoProviders.CreateAsync();
        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);
        await test.IncludeGroupsAsync("provider-a");
        var alpha = (await test.BuildAsync()).Single(x => x.DisplayName == "Alpha");
        await test.AssignBackupAsync(alpha.ChannelId!, "Alpha", "Bravo");
        await using (var db = test.Fixture.CreateDbContext())
        {
            await db.ProfileGroupFilters.Where(x => x.ProviderGroup.ProviderId == "provider-a")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Decision, "exclude"));
        }

        await test.RefreshAsync(PrimaryPlaylist, BackupPlaylist);

        Assert.IsEmpty(await test.ReadLineupAsync());
    }

    [TestMethod]
    public async Task MoviesAndEpisodes_KeepTheirKeys_WhenBuiltFromTheStoredCatalog()
    {
        const string catalog =
            "#EXTM3U\n" +
            "#EXTINF:-1 tvg-id=\"film.example\" group-title=\"Films\",Some Film\n" +
            "http://a.example.invalid/movie/alice/s3cret/10.mp4\n" +
            "#EXTINF:-1 tvg-id=\"show.example\" group-title=\"Shows\",Some Show S01 E01\n" +
            "http://a.example.invalid/series/alice/s3cret/11.mkv\n";
        await using var test = await TwoProviders.CreateAsync();
        await using (var db = test.Fixture.CreateDbContext())
        {
            await db.Providers.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IncludeVod, true)
                .SetProperty(x => x.IncludeSeries, true));
        }

        await test.RefreshAsync(catalog, backup: null);
        var fetched = await test.ReadLineupAsync();
        var built = await test.BuildAsync();

        Assert.HasCount(2, fetched);
        CollectionAssert.AreEquivalent(fetched.Select(x => x.StreamKey).ToArray(), built.Select(x => x.StreamKey).ToArray());
    }

    [TestMethod]
    public async Task ContestedXtreamId_StaysWithTheItemPublishedFirst()
    {
        // Two keys wanting one ID, where the newcomer would win on ordering alone.
        var seen = new Dictionary<int, string>();
        string newcomer = string.Empty, published = string.Empty;
        for (var i = 0; newcomer.Length == 0; i++)
        {
            var key = $"key-{i:D7}";
            if (!seen.TryAdd(XtreamStreamIdCache.ToStreamId(key), key))
                (newcomer, published) = (seen[XtreamStreamIdCache.ToStreamId(key)], key);
        }

        await using var fixture = await Fixtures.CreateFixtureAsync();
        await using var db = fixture.CreateDbContext();
        db.Profiles.Add(Fixtures.NewProfile("profile-1"));
        var preferred = XtreamStreamIdCache.ToStreamId(published);
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var index = Path.Combine(directory, "channel_index.ndjson");
            await ChannelIndexStore.WriteAsync(index, Path.ChangeExtension(index, ".idx"), [Entry(published)], default);

            await XtreamIdReservations.UpdateAsync(db, "profile-1", [Entry(published), Entry(newcomer)], index, default);
            await db.SaveChangesAsync();

            var reserved = await XtreamIdReservations.LoadAsync(db, "profile-1", XtreamIdReservations.StreamKind, default);
            var assignment = XtreamStreamIdCache.BuildAssignment([published, newcomer], reserved);
            Assert.AreEqual(preferred, assignment.KeyToId[published]);
            Assert.AreNotEqual(preferred, assignment.KeyToId[newcomer]);

            // The holder leaving does not hand its ID to the other item.
            Assert.AreEqual(assignment.KeyToId[newcomer], XtreamStreamIdCache.BuildAssignment([newcomer], reserved).KeyToId[newcomer]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        static ChannelIndexEntry Entry(string key) =>
            new(key, key, null, null, null, null, null, key, $"http://a.example.invalid/live/{key}.ts");
    }

    [TestMethod]
    public void GuideMerge_TakesEachIdFromTheFirstProviderWithProgrammes()
    {
        const string first = "<tv><channel id=\"x\"><display-name>First X</display-name></channel><channel id=\"y\"><display-name>First Y</display-name></channel>"
            + "<programme channel=\"y\" start=\"1\"><title>Y one</title></programme></tv>";
        const string second = "<tv><channel id=\"x\"><display-name>Second X</display-name></channel><channel id=\"y\"><display-name>Second Y</display-name></channel>"
            + "<programme channel=\"x\" start=\"1\"><title>X two</title></programme><programme channel=\"y\" start=\"1\"><title>Y two</title></programme></tv>";

        var merged = XmltvMerger.Merge([first, second]);

        StringAssert.Contains(merged, "Second X");
        StringAssert.Contains(merged, "X two");
        StringAssert.Contains(merged, "First Y");
        StringAssert.Contains(merged, "Y one");
        Assert.IsFalse(merged.Contains("Y two") || merged.Contains("First X") || merged.Contains("Second Y"));
    }

    [TestMethod]
    public void CombinedGuides_DeclareTheEncodingTheyAreStoredIn()
    {
        const string guide = "<tv><channel id=\"x\"><display-name>Télé</display-name></channel></tv>";

        foreach (var combined in new[] { XmltvMerger.Merge([guide, guide]), XmltvMerger.Filter(guide, new HashSet<string> { "x" }) })
            StringAssert.StartsWith(combined, "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv ");
    }

    internal sealed class TwoProviders(Fixtures.TestFixture fixture, string directory) : IAsyncDisposable
    {
        public Fixtures.TestFixture Fixture { get; } = fixture;

        public static async Task<TwoProviders> CreateAsync()
        {
            var fixture = await Fixtures.CreateFixtureAsync();
            await using var db = fixture.CreateDbContext();
            db.Profiles.Add(Fixtures.NewProfile("profile-1"));
            var priority = 1;
            foreach (var id in (string[])["provider-a", "provider-b"])
            {
                var provider = Fixtures.NewProvider(id);
                provider.PlaylistUrl = $"http://{id}.example.invalid/list.m3u";
                provider.XmltvUrl = null;
                db.Providers.Add(provider);
                var link = Fixtures.NewProfileProvider(id, "profile-1");
                link.Priority = priority++;
                db.ProfileProviders.Add(link);
            }

            await db.SaveChangesAsync();
            return new TwoProviders(fixture, Directory.CreateTempSubdirectory().FullName);
        }

        /// <summary>Runs a full refresh. A provider given no playlist fails to fetch.</summary>
        public async Task RefreshAsync(string primary, string? backup)
        {
            await using var db = Fixture.CreateDbContext();
            var handler = new Playlists(primary, backup);
            await Fixtures.CreateBuilder(db, HttpStatusCode.OK, "", directory, handler: handler).RunAsync(CancellationToken.None);
        }

        public async Task AddProfileAsync(string profileId, params string[] providerIds)
        {
            await using var db = Fixture.CreateDbContext();
            db.Profiles.Add(Fixtures.NewProfile(profileId));
            db.ProfileProviders.AddRange(providerIds.Select(x => Fixtures.NewProfileProvider(x, profileId)));
            await db.SaveChangesAsync();
        }

        /// <summary>Runs the request with both providers available, and returns the hosts it downloaded from.</summary>
        public async Task<List<string>> UpdateAsync(RefreshRequest request)
        {
            await using var db = Fixture.CreateDbContext();
            var handler = new Playlists(PrimaryPlaylist, BackupPlaylist);
            var result = await Fixtures.CreateBuilder(db, HttpStatusCode.OK, "", directory, handler: handler).RunAsync(request, CancellationToken.None);
            Assert.IsNull(result.ErrorSummary);
            return handler.PlaylistHosts;
        }

        public async Task PublishBothAsync()
        {
            await RefreshAsync(PrimaryPlaylist, BackupPlaylist);
            await IncludeGroupsAsync("provider-a");
            await IncludeGroupsAsync("provider-b");
            await BuildAsync();
        }

        public async Task IncludeGroupsAsync(string providerId, int? autoNumberFrom = null)
        {
            await using var db = Fixture.CreateDbContext();
            await db.ProfileGroupFilters
                .Where(x => x.ProviderGroup.ProviderId == providerId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Decision, "include")
                    .SetProperty(x => x.ChannelMode, "all")
                    .SetProperty(x => x.AutoNumStart, autoNumberFrom)
                    .SetProperty(x => x.AutoNumEnd, autoNumberFrom + 10));
        }

        public async Task SetProviderEnabledAsync(string providerId, bool enabled)
        {
            await using var db = Fixture.CreateDbContext();
            await db.Providers.Where(x => x.ProviderId == providerId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, enabled));
        }

        public async Task AssignBackupAsync(string channelId, string primaryName, string backupName)
        {
            await using var db = Fixture.CreateDbContext();
            var priority = 1;
            foreach (var name in (string[])[primaryName, backupName])
            {
                var channel = await db.ProviderChannels.SingleAsync(x => x.DisplayName == name);
                db.ChannelSources.Add(new ChannelSource
                {
                    ChannelSourceId = Guid.NewGuid().ToString(),
                    ChannelId = channelId,
                    ProviderId = channel.ProviderId,
                    ProviderChannelId = channel.ProviderChannelId,
                    Priority = priority++,
                    Enabled = true,
                    HealthState = "unknown",
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow,
                });
            }

            await db.SaveChangesAsync();
        }

        public async Task<List<ChannelIndexEntry>> BuildAsync(string guide = "", string profileId = "profile-1")
        {
            await using (var db = Fixture.CreateDbContext())
                await Fixtures.CreateBuilder(db, HttpStatusCode.OK, guide, directory).BuildOnlyAsync(CancellationToken.None);

            return await ReadLineupAsync(profileId);
        }

        public async Task<List<ChannelIndexEntry>> ReadLineupAsync(string profileId = "profile-1")
        {
            await using var db = Fixture.CreateDbContext();
            var path = (await db.Snapshots.SingleAsync(x => x.Status == "active" && x.ProfileId == profileId)).ChannelIndexPath;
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

    private sealed class Playlists(string primary, string? backup) : HttpMessageHandler
    {
        public List<string> PlaylistHosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(".m3u", StringComparison.Ordinal))
                PlaylistHosts.Add(request.RequestUri.Host);
            var content = request.RequestUri!.Host.StartsWith("provider-a", StringComparison.Ordinal) ? primary : backup;
            return Task.FromResult(content is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content) });
        }
    }
}
