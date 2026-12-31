using M3Undle.Core.M3u;
using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static M3Undle.Web.Tests.Snapshots.CombinedLineupTests;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class CatalogSelectionTests
{
    // "Family" exists as live channels, movies and series, and as movies from both providers.
    private static readonly string Primary = PrimaryPlaylist + Live("Family", "Family Live", "a", 9)
        + Movie("Family", "Movie A", "a", 1) + Movie("Horror", "Movie B", "a", 2) + Movie(null, "Movie C", "a", 3)
        + Episode("Family", "Show A S01 E01", "a", 4) + Episode("Crime", "Show B S01 E01", "a", 5);
    private static readonly string Backup = BackupPlaylist + Movie("Family", "Movie D", "b", 1);

    [TestMethod]
    public async Task PickedCategories_ArePublishedForThatProfileOnly_AndByEveryKindOfBuild()
    {
        await using var test = await Setup.CreateAsync();
        await test.PickAsync("kids", CatalogModes.Picked, CatalogModes.Picked, ("provider-a", "Family", "vod"), ("provider-a", "Family", "series"));

        await test.Lineup.BuildAsync();
        var kids = await test.Lineup.ReadLineupAsync("kids");
        CollectionAssert.AreEquivalent(new[] { "Movie A", "Show A S01 E01" }, Titles(kids));
        CollectionAssert.AreEquivalent(
            new[] { "Movie A", "Movie B", "Movie C", "Movie D", "Show A S01 E01", "Show B S01 E01" }, Titles(await test.Lineup.ReadLineupAsync()));

        await test.Lineup.RefreshAsync(Primary, Backup);
        CollectionAssert.AreEquivalent(
            kids.Select(x => (x.StreamKey, x.DisplayName)).ToArray(),
            (await test.Lineup.ReadLineupAsync("kids")).Select(x => (x.StreamKey, x.DisplayName)).ToArray());
    }

    [TestMethod]
    public async Task MoviesAndSeries_AreChosenSeparately()
    {
        await using var test = await Setup.CreateAsync();

        await test.PickAsync("kids", CatalogModes.Off, CatalogModes.All);
        await test.Lineup.BuildAsync();
        CollectionAssert.AreEquivalent(new[] { "Show A S01 E01", "Show B S01 E01" }, Titles(await test.Lineup.ReadLineupAsync("kids")));

        // Movies without a category are listed, and can be picked, under Movies.
        await test.PickAsync("kids", CatalogModes.Picked, CatalogModes.Off, ("provider-a", "Movies", "vod"), ("provider-b", "Family", "vod"), ("provider-a", "Crime", "series"));
        await test.Lineup.BuildAsync();
        CollectionAssert.AreEquivalent(new[] { "Movie C", "Movie D" }, Titles(await test.Lineup.ReadLineupAsync("kids")));

        // Picks survive while they are not in use.
        Assert.IsTrue((await test.Catalog.GetAsync("kids", default))!.Categories.Single(x => x is { Name: "Crime", ContentType: "series" }).Picked);
    }

    [TestMethod]
    public async Task LiveOnlyProfile_HasNoTitles_AndKeepsItsChannels()
    {
        await using var test = await Setup.CreateAsync();
        await test.Lineup.IncludeGroupsAsync("provider-a", autoNumberFrom: 100);
        await test.Lineup.BuildAsync();
        var before = await test.Lineup.ReadLineupAsync("kids");

        await test.PickAsync("kids", CatalogModes.Off, CatalogModes.Off);
        await test.Lineup.BuildAsync();
        var after = await test.Lineup.ReadLineupAsync("kids");

        CollectionAssert.AreEquivalent(new[] { "Alpha", "Charlie", "Family Live" }, after.Select(x => x.DisplayName).ToArray());
        CollectionAssert.AreEquivalent(
            new int?[] { 100, 101, 102 }, after.Select(x => x.TvgChno).ToArray());
        CollectionAssert.AreEquivalent(
            after.Select(x => (x.StreamKey, x.TvgChno)).ToArray(),
            before.Where(x => !Titles(before).Contains(x.DisplayName)).Select(x => (x.StreamKey, x.TvgChno)).ToArray());
    }

    [TestMethod]
    public async Task CategoryAddedByTheProvider_StaysOutOfAPickedProfile_AndIsShownAsNew()
    {
        await using var test = await Setup.CreateAsync();
        await test.PickAsync("kids", CatalogModes.Picked, CatalogModes.Off, ("provider-a", "Family", "vod"));
        Assert.IsFalse((await test.Catalog.GetAsync("kids", default))!.Categories.Any(x => x.IsNew));

        await test.Lineup.RefreshAsync(Primary + Movie("Animation", "Movie N", "a", 20) + Movie("Family", "Movie F", "a", 21), Backup);

        CollectionAssert.AreEquivalent(new[] { "Movie A", "Movie F" }, Titles(await test.Lineup.ReadLineupAsync("kids")));
        CollectionAssert.AreEqual(new[] { "Animation" },
            (await test.Catalog.GetAsync("kids", default))!.Categories.Where(x => x.IsNew).Select(x => x.Name).ToArray());
    }

    [TestMethod]
    public async Task ProviderSwitch_StillComesFirst_AndAMissingPickedCategoryIsKept()
    {
        await using var test = await Setup.CreateAsync();
        await test.PickAsync("kids", CatalogModes.Picked, CatalogModes.Off, ("provider-a", "Family", "vod"), ("provider-b", "Family", "vod"));

        await using (var db = test.Lineup.Fixture.CreateDbContext())
            await db.Providers.Where(x => x.ProviderId == "provider-b").ExecuteUpdateAsync(s => s.SetProperty(x => x.IncludeVod, false));
        await test.Lineup.BuildAsync();
        CollectionAssert.AreEqual(new[] { "Movie A" }, Titles(await test.Lineup.ReadLineupAsync("kids")));

        // The provider drops the category for longer than unused ones are kept.
        await test.Lineup.RefreshAsync(PrimaryPlaylist + Movie("Horror", "Movie B", "a", 2), Backup);
        await using (var db = test.Lineup.Fixture.CreateDbContext())
            await db.ProviderGroups.Where(x => !x.Active).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenUtc, DateTime.UtcNow.AddYears(-1)));
        await test.Lineup.RefreshAsync(PrimaryPlaylist + Movie("Horror", "Movie B", "a", 2), Backup);

        var family = (await test.Catalog.GetAsync("kids", default))!.Categories.Single(x => x is { Name: "Family", ContentType: "vod", ProviderName: "provider-a" });
        Assert.AreEqual((true, false), (family.Picked, family.Available));
        await test.Lineup.RefreshAsync(Primary, Backup);
        CollectionAssert.AreEqual(new[] { "Movie A" }, Titles(await test.Lineup.ReadLineupAsync("kids")));
    }

    [TestMethod]
    public async Task Save_ChecksItsInput()
    {
        await using var test = await Setup.CreateAsync();
        Assert.IsNotNull(await test.Catalog.SetAsync("kids", new SetProfileCatalogRequest { MoviesMode = "some", SeriesMode = "all" }, default));
        Assert.IsNotNull(await test.Catalog.SetAsync("kids", new SetProfileCatalogRequest { MoviesMode = "picked", SeriesMode = "all", ProviderGroupIds = ["missing"] }, default));
        Assert.AreEqual(ProfileCatalogService.ProfileMissing,
            await test.Catalog.SetAsync("missing", new SetProfileCatalogRequest { MoviesMode = "all", SeriesMode = "all" }, default));
        Assert.IsEmpty(test.Trigger.Updated);
    }

    private static string Movie(string? group, string name, string host, int id) => Title(group, name, $"http://{host}.example.invalid/movie/alice/s3cret/{id}.mkv");
    private static string Episode(string? group, string name, string host, int id) => Title(group, name, $"http://{host}.example.invalid/series/alice/s3cret/{id}.mkv");
    private static string Title(string? group, string name, string url) =>
        $"#EXTINF:-1{(group is null ? "" : $" group-title=\"{group}\"")},{name}\n{url}\n";

    private static string[] Titles(List<ChannelIndexEntry> lineup) =>
        lineup.Where(x => LiveClassifier.ClassifyContent(x.StreamUrl) != "live").Select(x => x.DisplayName).ToArray();

    private sealed class Setup(TwoProviders lineup, ServiceProvider services) : IAsyncDisposable
    {
        public TwoProviders Lineup { get; } = lineup;
        public SharedGroupTests.Trigger Trigger { get; } = new();
        public ProfileCatalogService Catalog => field ??= new(services.GetRequiredService<IServiceScopeFactory>(), Trigger);

        /// <summary>Two synced providers with movies and series on, and a second profile that uses both.</summary>
        public static async Task<Setup> CreateAsync()
        {
            var lineup = await TwoProviders.CreateAsync();
            await lineup.AddProfileAsync("kids", "provider-a", "provider-b");
            await using (var db = lineup.Fixture.CreateDbContext())
                await db.Providers.ExecuteUpdateAsync(s => s.SetProperty(x => x.IncludeVod, true).SetProperty(x => x.IncludeSeries, true));
            await lineup.RefreshAsync(Primary, Backup);
            return new Setup(lineup, new ServiceCollection().AddScoped(_ => lineup.Fixture.CreateDbContext()).BuildServiceProvider());
        }

        public async Task PickAsync(string profileId, string movies, string series, params (string ProviderId, string Name, string ContentType)[] categories)
        {
            await using var db = Lineup.Fixture.CreateDbContext();
            var ids = new List<string>();
            foreach (var (providerId, name, type) in categories)
                ids.Add((await db.ProviderGroups.SingleAsync(x => x.ProviderId == providerId && x.RawName == name && x.ContentType == type)).ProviderGroupId);
            Trigger.Updated.Clear();
            Assert.IsNull(await Catalog.SetAsync(profileId, new SetProfileCatalogRequest { MoviesMode = movies, SeriesMode = series, ProviderGroupIds = ids }, default));
            CollectionAssert.AreEqual(new[] { profileId }, Trigger.Updated);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await Lineup.DisposeAsync();
        }
    }
}
