using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application;

[TestClass]
public sealed class ProfilesPageServiceTests
{
    [TestMethod]
    public async Task SetProfileActiveAsync_SwitchesActiveProfile_AndTriggersRefresh()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true), ("p2", false));

        var refreshTrigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            refreshTrigger,
            new AppEventBus());

        await SeedProfileProviderAsync(fixture, "p2");

        var error = await service.SetProfileActiveAsync("p2", CancellationToken.None);

        Assert.IsNull(error);
        Assert.AreEqual(1, refreshTrigger.TriggerRefreshCallCount);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        var p2 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p2");
        Assert.IsFalse(p1.IsActive);
        Assert.IsTrue(p2.IsActive);
    }

    [TestMethod]
    public async Task SetProviderOrderAsync_SavesTheOrder_AndRejectsAnIncompleteList()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true));
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var id in (string[])["a", "b", "c"])
            {
                db.Providers.Add(new Provider
                {
                    ProviderId = id, Name = id, Enabled = true, PlaylistUrl = "http://example.invalid", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
                });
                db.ProfileProviders.Add(new ProfileProvider { ProfileId = "p1", ProviderId = id, Priority = 1, Enabled = true });
            }

            await db.SaveChangesAsync();
        }

        var trigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(fixture.Services.GetRequiredService<IServiceScopeFactory>(), trigger, new AppEventBus());

        Assert.AreEqual((true, null), await service.SetProviderOrderAsync("p1", ["c", "a", "b"], CancellationToken.None));
        foreach (var bad in (string[][])[["a", "b"], ["a", "b", "b"], ["a", "b", "x"]])
            Assert.IsNotNull((await service.SetProviderOrderAsync("p1", bad, CancellationToken.None)).Error);
        Assert.IsFalse((await service.SetProviderOrderAsync("missing", ["a"], CancellationToken.None)).Found);

        var detail = await service.GetProfileDetailAsync("p1", CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "c", "a", "b" }, detail!.Profile.Providers.Select(x => x.ProviderId).ToArray());
        Assert.AreEqual(0, trigger.TriggerRefreshCallCount);
    }

    [TestMethod]
    public async Task SetProfileActiveAsync_WhenAlreadyPublished_StartsNoRun()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true), ("p2", false));
        await SeedProfileProviderAsync(fixture, "p2");
        await using (var db = fixture.CreateDbContext())
        {
            db.Snapshots.Add(new Snapshot
            {
                SnapshotId = "s2", ProfileId = "p2", Status = "active", CreatedUtc = DateTime.UtcNow,
                PlaylistPath = "", XmltvPath = "", ChannelIndexPath = "", StatusJsonPath = "",
            });
            await db.SaveChangesAsync();
        }

        var trigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(fixture.Services.GetRequiredService<IServiceScopeFactory>(), trigger, new AppEventBus());

        Assert.IsNull(await service.SetProfileActiveAsync("p2", CancellationToken.None));
        Assert.AreEqual(0, trigger.TriggerRefreshCallCount);
    }

    [TestMethod]
    public async Task SetProvidersAsync_AddsRemovesAndReorders_InOneRun()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true), ("p2", false));
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var id in (string[])["a", "b", "c", "off"])
            {
                db.Providers.Add(new Provider
                {
                    ProviderId = id, Name = id, Enabled = id != "off", PlaylistUrl = "http://example.invalid", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
                });
            }

            db.ProfileProviders.Add(new ProfileProvider { ProfileId = "p1", ProviderId = "a", Priority = 1, Enabled = true });
            db.ProfileProviders.Add(new ProfileProvider { ProfileId = "p1", ProviderId = "b", Priority = 2, Enabled = true });
            db.ProfileProviders.Add(new ProfileProvider { ProfileId = "p2", ProviderId = "a", Priority = 1, Enabled = true });
            await db.SaveChangesAsync();
        }

        var trigger = new TestRefreshTrigger { IsRefreshingValue = true };
        var service = new ProfilesPageService(fixture.Services.GetRequiredService<IServiceScopeFactory>(), trigger, new AppEventBus());

        Assert.AreEqual((true, null, true), await service.SetProvidersAsync("p1", ["c", "b"], CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "p1" }, trigger.UpdatedProfiles);

        // Neither an order on its own nor a disabled provider changes what is published.
        Assert.AreEqual((true, null, false), await service.SetProvidersAsync("p1", ["b", "c", "off"], CancellationToken.None));
        Assert.IsNotNull((await service.SetProvidersAsync("p1", ["a", "a"], CancellationToken.None)).Error);
        Assert.IsNotNull((await service.SetProvidersAsync("p1", ["x"], CancellationToken.None)).Error);
        Assert.IsFalse((await service.SetProvidersAsync("missing", ["a"], CancellationToken.None)).Found);
        Assert.HasCount(1, trigger.UpdatedProfiles);

        await using var verify = fixture.CreateDbContext();
        var links = await verify.ProfileProviders.OrderBy(x => x.ProfileId).ThenBy(x => x.Priority).ToListAsync();
        CollectionAssert.AreEqual(
            new[] { "p1:b", "p1:c", "p1:off", "p2:a" },
            links.Select(x => $"{x.ProfileId}:{x.ProviderId}").ToArray());
    }

    [TestMethod]
    public async Task SetProfileActiveAsync_WhenRefreshInProgress_ReturnsConflict()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true));

        var refreshTrigger = new TestRefreshTrigger { IsRefreshingValue = true };
        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            refreshTrigger,
            new AppEventBus());

        var error = await service.SetProfileActiveAsync("p1", CancellationToken.None);

        Assert.IsNotNull(error);
        Assert.AreEqual(0, refreshTrigger.TriggerRefreshCallCount);
    }

    [TestMethod]
    public async Task SetProfileActiveAsync_WhenTargetProfileDisabled_ReturnsErrorAndDoesNotSwitchActiveProfile()
    {
        await using var fixture = await CreateFixtureAsync();

        var now = DateTime.UtcNow;
        await using (var db = fixture.CreateDbContext())
        {
            db.Profiles.Add(new Profile
            {
                ProfileId = "p1",
                Name = "Profile 1",
                Enabled = true,
                IsActive = true,
                OutputName = "m3undle",
                MergeMode = "replace",
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            db.Profiles.Add(new Profile
            {
                ProfileId = "p2",
                Name = "Profile 2",
                Enabled = false,
                IsActive = false,
                OutputName = "m3undle",
                MergeMode = "replace",
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            await db.SaveChangesAsync();
        }

        var refreshTrigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            refreshTrigger,
            new AppEventBus());

        var error = await service.SetProfileActiveAsync("p2", CancellationToken.None);

        Assert.AreEqual("Disabled profiles cannot be activated.", error);
        Assert.AreEqual(0, refreshTrigger.TriggerRefreshCallCount);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        var p2 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p2");
        Assert.IsTrue(p1.IsActive);
        Assert.IsFalse(p2.IsActive);
    }

    [TestMethod]
    public async Task AutoActivateProfileIfNoneAsync_WhenNoActiveProfile_ActivatesTargetAndTriggersRefresh()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", false), ("p2", false));

        var refreshTrigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            refreshTrigger,
            new AppEventBus());

        await service.AutoActivateProfileIfNoneAsync("p2", CancellationToken.None);

        Assert.AreEqual(1, refreshTrigger.TriggerRefreshCallCount);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        var p2 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p2");
        Assert.IsFalse(p1.IsActive);
        Assert.IsTrue(p2.IsActive);
    }

    [TestMethod]
    public async Task AutoActivateProfileIfNoneAsync_WhenActiveProfileExists_DoesNotChangeActiveProfile()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true), ("p2", false));

        var refreshTrigger = new TestRefreshTrigger();
        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            refreshTrigger,
            new AppEventBus());

        await service.AutoActivateProfileIfNoneAsync("p2", CancellationToken.None);

        Assert.AreEqual(0, refreshTrigger.TriggerRefreshCallCount);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        var p2 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p2");
        Assert.IsTrue(p1.IsActive);
        Assert.IsFalse(p2.IsActive);
    }

    [TestMethod]
    public async Task SetProfileEnabledAsync_DisablesProfile()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", false));

        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            new TestRefreshTrigger(),
            new AppEventBus());

        var error = await service.SetProfileEnabledAsync("p1", enabled: false, CancellationToken.None);

        Assert.IsNull(error);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        Assert.IsFalse(p1.Enabled);
    }

    [TestMethod]
    public async Task SetProfileEnabledAsync_EnablesProfile()
    {
        await using var fixture = await CreateFixtureAsync();

        var now = DateTime.UtcNow;
        await using (var db = fixture.CreateDbContext())
        {
            db.Profiles.Add(new Profile
            {
                ProfileId = "p1",
                Name = "Profile 1",
                Enabled = false,
                IsActive = false,
                OutputName = "m3undle",
                MergeMode = "replace",
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            await db.SaveChangesAsync();
        }

        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            new TestRefreshTrigger(),
            new AppEventBus());

        var error = await service.SetProfileEnabledAsync("p1", enabled: true, CancellationToken.None);

        Assert.IsNull(error);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        Assert.IsTrue(p1.Enabled);
    }

    [TestMethod]
    public async Task SetProfileEnabledAsync_WhenDisablingActiveProfile_AlsoDeactivatesIt()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true));

        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            new TestRefreshTrigger(),
            new AppEventBus());

        var error = await service.SetProfileEnabledAsync("p1", enabled: false, CancellationToken.None);

        Assert.IsNull(error);

        await using var verify = fixture.CreateDbContext();
        var p1 = await verify.Profiles.SingleAsync(x => x.ProfileId == "p1");
        Assert.IsFalse(p1.Enabled);
        Assert.IsFalse(p1.IsActive, "Disabling the active profile must also deactivate it.");
    }

    [TestMethod]
    public async Task SetProfileEnabledAsync_WhenProfileNotFound_ReturnsError()
    {
        await using var fixture = await CreateFixtureAsync();

        var service = new ProfilesPageService(
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            new TestRefreshTrigger(),
            new AppEventBus());

        var error = await service.SetProfileEnabledAsync("does-not-exist", enabled: false, CancellationToken.None);

        Assert.IsNotNull(error);
    }

    [TestMethod]
    public async Task DeleteProfileAsync_PublishesStateChangeEvent()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProfilesAsync(fixture.Connection, ("p1", true));

        var eventBus = new AppEventBus();
        var reader = eventBus.Subscribe(out var unsubscriber);
        try
        {
            var service = new ProfilesPageService(
                fixture.Services.GetRequiredService<IServiceScopeFactory>(),
                new TestRefreshTrigger(),
                eventBus);

            var error = await service.DeleteProfileAsync("p1", CancellationToken.None);

            Assert.IsNull(error);
            Assert.IsTrue(reader.TryRead(out var evt));
            Assert.AreEqual(AppEventKind.ProviderChanged, evt.Kind);
        }
        finally
        {
            unsubscriber.Dispose();
        }
    }

    private static async Task SeedProfilesAsync(SqliteConnection connection, params (string ProfileId, bool IsActive)[] profiles)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var db = new ApplicationDbContext(options);

        var now = DateTime.UtcNow;
        foreach (var profile in profiles)
        {
            db.Profiles.Add(new Profile
            {
                ProfileId = profile.ProfileId,
                Name = profile.ProfileId,
                Enabled = true,
                IsActive = profile.IsActive,
                OutputName = "m3undle",
                MergeMode = "replace",
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }

        await db.SaveChangesAsync();
    }

    private static async Task SeedProfileProviderAsync(TestFixture fixture, string profileId)
    {
        await using var db = fixture.CreateDbContext();
        var now = DateTime.UtcNow;
        var provider = new Provider
        {
            ProviderId = Guid.NewGuid().ToString(),
            Name = "Test Provider",
            Enabled = true,
            PlaylistUrl = "http://example.com/playlist.m3u",
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        db.Providers.Add(provider);
        db.ProfileProviders.Add(new ProfileProvider
        {
            ProfileId = profileId,
            ProviderId = provider.ProviderId,
            Priority = 1,
            Enabled = true,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<TestFixture> CreateFixtureAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection));
        var provider = services.BuildServiceProvider();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
        }

        return new TestFixture(connection, provider);
    }

    private sealed class TestFixture(SqliteConnection connection, ServiceProvider services) : IAsyncDisposable
    {
        public SqliteConnection Connection { get; } = connection;
        public ServiceProvider Services { get; } = services;

        public ApplicationDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(Connection)
                .Options;
            return new ApplicationDbContext(options);
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await Connection.DisposeAsync();
        }
    }

    private sealed class TestRefreshTrigger : IRefreshTrigger
    {
        public bool IsRefreshingValue { get; set; }
        public int TriggerRefreshCallCount { get; private set; }

        public bool IsRefreshing => IsRefreshingValue;
        public DateTime? RefreshStartedAt => null;
        public string? CurrentActivity => null;

        public bool TriggerRefresh()
        {
            TriggerRefreshCallCount++;
            return true;
        }

        public List<string> UpdatedProfiles { get; } = [];
        public void QueueProfileUpdate(IReadOnlyCollection<string> profileIds, IReadOnlyCollection<string>? fetchProviderIds = null)
        {
            UpdatedProfiles.AddRange(profileIds);
            TriggerRefresh();
        }

        public bool TriggerBuildOnly() => true;
        public void CancelRefresh() { }
    }
}
