using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace M3Undle.Web.Tests.Application;

[TestClass]
public sealed class ChannelSourceServiceTests
{
    [TestMethod]
    public async Task Get_WithoutAssignedSources_ReturnsTheOriginalChannelAsPrimary()
    {
        await using var fixture = await Fixture.CreateAsync();

        var sources = await fixture.ReadAsync();

        CollectionAssert.AreEqual(new[] { "a1" }, sources);
        Assert.AreEqual(0, (await fixture.Service.ListChannelsAsync("profile-1", CancellationToken.None)).Single().BackupCount);
    }

    [TestMethod]
    public async Task Set_AddsReordersAndRemoves_KeepingTheRowsAndTheStreamKey()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.SetAsync("a1", "b1", "a2");
        var rowOfB = await fixture.QueryAsync(db => db.ChannelSources.Where(x => x.ProviderChannelId == "b1").Select(x => x.ChannelSourceId).SingleAsync());

        // Swapping neighbours reuses priorities that are unique per channel.
        await fixture.SetAsync("b1", "a1", "a2");
        CollectionAssert.AreEqual(new[] { "b1", "a1", "a2" }, await fixture.ReadAsync());

        await fixture.SetAsync("a2", "b1");
        CollectionAssert.AreEqual(new[] { "a2", "b1" }, await fixture.ReadAsync());

        Assert.AreEqual(rowOfB, await fixture.QueryAsync(db => db.ChannelSources.Where(x => x.ProviderChannelId == "b1").Select(x => x.ChannelSourceId).SingleAsync()));
        Assert.AreEqual("published-key", await fixture.QueryAsync(db => db.StreamKeys.Select(x => x.Value).SingleAsync()));
    }

    [TestMethod]
    public async Task Set_BackToTheOriginalChannelOnly_StoresNothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetAsync("a1", "b1");

        await fixture.SetAsync("a1");

        Assert.AreEqual(0, await fixture.QueryAsync(db => db.ChannelSources.CountAsync()));
        CollectionAssert.AreEqual(new[] { "a1" }, await fixture.ReadAsync());
    }

    [TestMethod]
    [DataRow("", DisplayName = "No sources")]
    [DataRow("a1,a1", DisplayName = "Duplicate")]
    [DataRow("a1,missing", DisplayName = "Unknown channel")]
    [DataRow("a1,c1", DisplayName = "Provider not linked to the profile")]
    [DataRow("a1,b-movie", DisplayName = "Not a live channel")]
    public async Task Set_NotAcceptable_ChangesNothing(string ids)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetAsync("a1", "b1");

        var (found, error) = await fixture.Service.SetAsync(
            "profile-1", "channel-1", ids.Split(',', StringSplitOptions.RemoveEmptyEntries), CancellationToken.None);

        Assert.IsTrue(found);
        Assert.IsNotNull(error);
        CollectionAssert.AreEqual(new[] { "a1", "b1" }, await fixture.ReadAsync());
    }

    [TestMethod]
    public async Task Set_AssignedSourceUnavailable_IsRetainedAndShownAsUnavailable()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetAsync("a1", "b1");
        await fixture.QueryAsync(db => db.Providers.Where(x => x.ProviderId == "b").ExecuteUpdateAsync(x => x.SetProperty(p => p.Enabled, false)));
        await fixture.QueryAsync(db => db.ProviderChannels.Where(x => x.ProviderChannelId == "b1").ExecuteUpdateAsync(x => x.SetProperty(p => p.Active, false)));

        await fixture.SetAsync("b1", "a1");

        var sources = (await fixture.Service.GetAsync("profile-1", "channel-1", CancellationToken.None))!.Sources;
        CollectionAssert.AreEqual(new[] { "b1", "a1" }, sources.Select(x => x.ProviderChannelId).ToArray());
        CollectionAssert.AreEqual(new[] { false, true }, sources.Select(x => x.Available).ToArray());
    }

    [TestMethod]
    public async Task Set_ChannelOfAnotherProfile_IsNotFound()
    {
        await using var fixture = await Fixture.CreateAsync();

        var (found, _) = await fixture.Service.SetAsync("profile-2", "channel-1", ["a1"], CancellationToken.None);

        Assert.IsFalse(found);
        Assert.IsNull(await fixture.Service.GetAsync("profile-2", "channel-1", CancellationToken.None));
    }

    [TestMethod]
    [DataRow("news", "b1,a1")]
    [DataRow("100%", "a2")]
    [DataRow("n", "")]
    public async Task SearchCandidates_ReturnsLiveChannelsOfLinkedProviders(string search, string expected)
    {
        await using var fixture = await Fixture.CreateAsync();

        var matches = await fixture.Service.SearchCandidatesAsync("profile-1", search, CancellationToken.None);

        Assert.AreEqual(expected, string.Join(",", matches.Select(x => x.ProviderChannelId)));
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider services) : IAsyncDisposable
    {
        public ChannelSourceService Service { get; } = new(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ChannelSourceService>.Instance);

        public async Task SetAsync(params string[] ids)
            => Assert.AreEqual((true, null), await Service.SetAsync("profile-1", "channel-1", ids, CancellationToken.None));

        public async Task<string[]> ReadAsync()
            => (await Service.GetAsync("profile-1", "channel-1", CancellationToken.None))!.Sources.Select(x => x.ProviderChannelId).ToArray();

        public async Task<T> QueryAsync<T>(Func<ApplicationDbContext, Task<T>> query)
        {
            await using var scope = services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection()
                .AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection))
                .BuildServiceProvider();
            var fixture = new Fixture(connection, services);
            await fixture.QueryAsync(async db =>
            {
                await db.Database.EnsureCreatedAsync();
                var now = DateTime.UtcNow;
                foreach (var id in new[] { "profile-1", "profile-2" })
                {
                    db.Profiles.Add(new Profile
                    {
                        ProfileId = id, Name = id, OutputName = id, MergeMode = "replace", Enabled = true, CreatedUtc = now, UpdatedUtc = now,
                    });
                }

                foreach (var (provider, linked, channels) in new[]
                         {
                             ("a", true, new[] { ("a1", "News One", "live"), ("a2", "100% Sport", "live") }),
                             ("b", true, [("b1", "NEWS 1 HD", "live"), ("b-movie", "News: The Movie", "vod")]),
                             ("c", false, [("c1", "News Elsewhere", "live")]),
                         })
                {
                    db.Providers.Add(new Provider
                    {
                        ProviderId = provider, Name = provider, Enabled = true, PlaylistUrl = $"http://{provider}.example.invalid/list.m3u",
                        CreatedUtc = now, UpdatedUtc = now,
                    });
                    db.FetchRuns.Add(new FetchRun { FetchRunId = provider, ProviderId = provider, StartedUtc = now, Status = "ok", Type = "snapshot" });
                    if (linked)
                        db.ProfileProviders.Add(new ProfileProvider { ProfileId = "profile-1", ProviderId = provider, Priority = 1, Enabled = true });
                    foreach (var (id, name, type) in channels)
                    {
                        db.ProviderChannels.Add(new ProviderChannel
                        {
                            ProviderChannelId = id, ProviderId = provider, DisplayName = name, StreamUrl = $"http://{provider}.example.invalid/{id}",
                            FirstSeenUtc = now, LastSeenUtc = now, Active = true, ContentType = type, LastFetchRunId = provider,
                        });
                    }
                }

                var channel = new CanonicalChannel
                {
                    ChannelId = "channel-1", ProfileId = "profile-1", DisplayName = "News One", ChannelNumber = 1,
                    OriginProviderChannelId = "a1", PlacementKey = PublishedChannelIdentity.LineupPlacement,
                    Enabled = true, EventPolicy = "none", CreatedUtc = now, UpdatedUtc = now,
                };
                db.CanonicalChannels.Add(channel);
                db.StreamKeys.Add(new StreamKey { Value = "published-key", ProfileId = "profile-1", Channel = channel, CreatedUtc = now });
                return await db.SaveChangesAsync();
            });
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
