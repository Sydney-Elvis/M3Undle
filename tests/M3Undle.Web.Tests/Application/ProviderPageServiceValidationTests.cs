using M3Undle.Web.Application;
using M3Undle.Web.Application.Maintenance;
using M3Undle.Web.Contracts.Providers;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application;

[TestClass]
public sealed class ProviderPageServiceValidationTests
{
    [TestMethod]
    public async Task CreateProviderAsync_WhenPlaylistAndXtreamInputsMixed_ReturnsValidationError()
    {
        await using var fixture = await CreateFixtureAsync();
        var service = CreateService(fixture.Services);

        var request = new CreateProviderRequest
        {
            Name = "Mixed Provider",
            PlaylistUrl = "https://example.test/playlist.m3u8",
            XtreamBaseUrl = "https://panel.example.test",
            XtreamUsername = "user",
            XtreamPassword = "pass",
            TimeoutSeconds = 120,
        };

        var (provider, error) = await service.CreateProviderAsync(request, CancellationToken.None);

        Assert.IsNull(provider);
        Assert.AreEqual("Playlist/file fields and Xtream fields are mutually exclusive.", error);

        await using var verify = fixture.CreateDbContext();
        Assert.AreEqual(0, await verify.Providers.CountAsync());
    }

    [TestMethod]
    public async Task CreateProviderAsync_WhenXtreamFieldsProvidedWithoutBaseUrl_ReturnsValidationError()
    {
        await using var fixture = await CreateFixtureAsync();
        var service = CreateService(fixture.Services);

        var request = new CreateProviderRequest
        {
            Name = "Invalid Xtream Provider",
            XtreamUsername = "user",
            XtreamPassword = "pass",
            XtreamIncludeXmltv = true,
            TimeoutSeconds = 120,
        };

        var (provider, error) = await service.CreateProviderAsync(request, CancellationToken.None);

        Assert.IsNull(provider);
        Assert.AreEqual("xtreamUsername/xtreamPassword/xtreamIncludeXmltv require xtreamBaseUrl.", error);

        await using var verify = fixture.CreateDbContext();
        Assert.AreEqual(0, await verify.Providers.CountAsync());
    }

    [TestMethod]
    public async Task DeleteProviderAsync_WhenRefreshInProgress_ReturnsConflictError()
    {
        await using var fixture = await CreateFixtureAsync();
        var service = CreateService(
            fixture.Services,
            refreshTrigger: new TestRefreshTrigger(isRefreshing: true));

        var error = await service.DeleteProviderAsync("provider-1", CancellationToken.None);

        Assert.AreEqual("A snapshot refresh is currently in progress. Please wait for it to finish before deleting a provider.", error);
    }

    [TestMethod]
    public async Task DeleteProviderAsync_WhenProviderDoesNotExist_ReturnsNotFound()
    {
        await using var fixture = await CreateFixtureAsync();
        var service = CreateService(fixture.Services);

        var error = await service.DeleteProviderAsync("missing-provider", CancellationToken.None);

        Assert.AreEqual("Provider not found.", error);
    }

    [TestMethod]
    public async Task DeleteProviderAsync_WhenProviderExists_DeletesProviderAndDependents()
    {
        await using var fixture = await CreateFixtureAsync();

        const string providerId = "provider-1";
        const string profileId = "profile-1";
        const string fetchRunId = "fetch-1";
        const string providerGroupId = "provider-group-1";
        const string providerChannelId = "provider-channel-1";
        const string canonicalChannelId = "canonical-channel-1";

        await using (var seed = fixture.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            seed.Profiles.Add(new Profile
            {
                ProfileId = profileId,
                Name = "Primary Profile",
                OutputName = "m3undle",
                MergeMode = "replace",
                Enabled = true,
                IsActive = true,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            seed.Providers.Add(new Provider
            {
                ProviderId = providerId,
                Name = "Provider One",
                Enabled = true,
                PlaylistUrl = "https://example.test/playlist.m3u",
                TimeoutSeconds = 120,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            seed.FetchRuns.Add(new FetchRun
            {
                FetchRunId = fetchRunId,
                ProviderId = providerId,
                StartedUtc = now,
                FinishedUtc = now,
                Status = "success",
                Type = "snapshot",
            });
            seed.ProviderGroups.Add(new ProviderGroup
            {
                ProviderGroupId = providerGroupId,
                ProviderId = providerId,
                RawName = "News",
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Active = true,
                ContentType = "live",
            });
            seed.ProviderChannels.Add(new ProviderChannel
            {
                ProviderChannelId = providerChannelId,
                ProviderId = providerId,
                DisplayName = "Channel One",
                StreamUrl = "https://example.test/stream/1",
                ProviderGroupId = providerGroupId,
                FirstSeenUtc = now,
                LastSeenUtc = now,
                Active = true,
                ContentType = "live",
                LastFetchRunId = fetchRunId,
            });
            seed.ProfileProviders.Add(new ProfileProvider
            {
                ProfileId = profileId,
                ProviderId = providerId,
                Priority = 1,
                Enabled = true,
            });
            seed.CanonicalChannels.Add(new CanonicalChannel
            {
                ChannelId = canonicalChannelId,
                ProfileId = profileId,
                DisplayName = "Canonical Channel One",
                ChannelNumber = 1,
                Enabled = true,
                IsEvent = false,
                EventPolicy = "none",
                CreatedUtc = now,
                UpdatedUtc = now,
            });
            seed.ChannelSources.Add(new ChannelSource
            {
                ChannelSourceId = "channel-source-1",
                ChannelId = canonicalChannelId,
                ProviderId = providerId,
                ProviderChannelId = providerChannelId,
                Priority = 1,
                Enabled = true,
                HealthState = "healthy",
                CreatedUtc = now,
                UpdatedUtc = now,
            });

            await seed.SaveChangesAsync();
        }

        var eventBus = new AppEventBus();
        var reader = eventBus.Subscribe(out var unsubscriber);
        try
        {
            var service = CreateService(fixture.Services, eventBus: eventBus);

            var error = await service.DeleteProviderAsync(providerId, CancellationToken.None);

            Assert.IsNull(error);
            Assert.IsTrue(reader.TryRead(out var evt));
            Assert.AreEqual(AppEventKind.ProviderChanged, evt.Kind);
        }
        finally
        {
            unsubscriber.Dispose();
        }

        await using var verify = fixture.CreateDbContext();
        Assert.AreEqual(0, await verify.ChannelSources.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(0, await verify.ProviderChannels.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(0, await verify.ProviderGroups.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(0, await verify.FetchRuns.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(0, await verify.ProfileProviders.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(0, await verify.Providers.CountAsync(x => x.ProviderId == providerId));
        Assert.AreEqual(1, await verify.Profiles.CountAsync(x => x.ProfileId == profileId));
        Assert.AreEqual(1, await verify.CanonicalChannels.CountAsync(x => x.ChannelId == canonicalChannelId));
    }

    [TestMethod]
    public async Task DeleteProviderAsync_WhileDatabaseCompactionIsRunning_IsRefusedWithoutTouchingData()
    {
        await using var compaction = await Maintenance.CompactionFixture.CreateAsync();
        await compaction.InsertFillerAsync(3000);
        await compaction.DeleteFillerAboveAsync(300);
        var blocking = new Maintenance.BlockingScopeFactory(compaction.ScopeFactory);
        var compactionService = compaction.CreateSiblingService(blocking);
        Assert.IsTrue((await compactionService.TryStartAsync(CancellationToken.None)).Started);
        Assert.IsTrue(blocking.WaitUntilEntered(TimeSpan.FromSeconds(10)));

        await using var fixture = await CreateFixtureAsync();
        var service = CreateService(fixture.Services, databaseCompaction: compactionService);

        var error = await service.DeleteProviderAsync("provider-that-does-not-matter", CancellationToken.None);

        StringAssert.Contains(error, "compaction");

        blocking.Release();
        await compactionService.WhenIdleAsync();
    }

    [TestMethod]
    public async Task CreateProviderAsync_WhileARefreshIsRunning_StillQueuesItsOwn()
    {
        await using var fixture = await CreateFixtureAsync();
        var trigger = new TestRefreshTrigger(isRefreshing: true);

        var (provider, error) = await CreateService(fixture.Services, trigger).CreateProviderAsync(
            new CreateProviderRequest { Name = "Second", PlaylistUrl = "https://example.test/playlist.m3u", TimeoutSeconds = 120 },
            CancellationToken.None);

        Assert.IsNotNull(provider, error);
        Assert.AreEqual($"update {provider.AssociatedProfileIds.Single()} fetch {provider.ProviderId}", trigger.Queued.Single());
    }

    [TestMethod]
    [DataRow(true, false, "build")]
    [DataRow(false, true, "update  fetch provider-1")]
    [DataRow(true, true, "")]
    public async Task SetProviderEnabledAsync_QueuesTheRunTheLineupNeeds(bool before, bool after, string expected)
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProviderAsync(fixture, before, []);
        var trigger = new TestRefreshTrigger(isRefreshing: true);

        await CreateService(fixture.Services, trigger).SetProviderEnabledAsync("provider-1", after, CancellationToken.None);

        Assert.AreEqual(expected, string.Join(",", trigger.Queued));
    }

    [TestMethod]
    public async Task UpdateProviderAsync_LinkedInTheEditThatChangedTheAddress_DownloadsIt()
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProviderAsync(fixture, enabled: true, ["profile-1"]);
        var trigger = new TestRefreshTrigger();

        var error = await CreateService(fixture.Services, trigger).UpdateProviderAsync("provider-1", new UpdateProviderRequest
        {
            Name = "Provider One",
            PlaylistUrl = "https://example.test/moved.m3u",
            Enabled = true,
            TimeoutSeconds = 120,
            AssociateToProfileIds = ["profile-1", "profile-2"],
        }, CancellationToken.None);

        Assert.IsNull(error);
        Assert.AreEqual("update profile-2 fetch provider-1", trigger.Queued.Single());
    }

    [TestMethod]
    [DataRow("profile-1", "profile-1,profile-2", "update profile-2 fetch ")]
    [DataRow("profile-1,profile-2", "profile-1", "update profile-2 fetch ")]
    [DataRow("profile-1,profile-2", "profile-1,profile-2", "")]
    public async Task UpdateProviderAsync_ProfileLinksChanged_QueuesTheRunTheLineupNeeds(string before, string after, string expected)
    {
        await using var fixture = await CreateFixtureAsync();
        await SeedProviderAsync(fixture, enabled: true, before.Split(','));
        var trigger = new TestRefreshTrigger();

        var error = await CreateService(fixture.Services, trigger).UpdateProviderAsync("provider-1", new UpdateProviderRequest
        {
            Name = "Provider One",
            PlaylistUrl = "https://example.test/playlist.m3u",
            Enabled = true,
            TimeoutSeconds = 120,
            AssociateToProfileIds = [.. after.Split(',')],
        }, CancellationToken.None);

        Assert.IsNull(error);
        Assert.AreEqual(expected, string.Join(",", trigger.Queued));
        await using var verify = fixture.CreateDbContext();
        CollectionAssert.AreEquivalent(after.Split(','), await verify.ProfileProviders.Select(x => x.ProfileId).ToListAsync());
    }

    private static async Task SeedProviderAsync(TestFixture fixture, bool enabled, string[] linkedProfileIds)
    {
        await using var db = fixture.CreateDbContext();
        var now = DateTime.UtcNow;
        db.Providers.Add(new Provider
        {
            ProviderId = "provider-1",
            Name = "Provider One",
            Enabled = enabled,
            PlaylistUrl = "https://example.test/playlist.m3u",
            TimeoutSeconds = 120,
            CreatedUtc = now,
            UpdatedUtc = now,
        });
        foreach (var id in new[] { "profile-1", "profile-2" })
        {
            db.Profiles.Add(new Profile
            {
                ProfileId = id,
                Name = id,
                OutputName = id,
                MergeMode = "replace",
                Enabled = true,
                CreatedUtc = now,
                UpdatedUtc = now,
            });
        }
        foreach (var id in linkedProfileIds)
            db.ProfileProviders.Add(new ProfileProvider { ProfileId = id, ProviderId = "provider-1", Priority = 1, Enabled = true });
        await db.SaveChangesAsync();
    }

    private static ProviderPageService CreateService(
        ServiceProvider services,
        IRefreshTrigger? refreshTrigger = null,
        AppEventBus? eventBus = null,
        DatabaseCompactionService? databaseCompaction = null)
    {
        var envVars = new EnvironmentVariableService(NullLogger<EnvironmentVariableService>.Instance);
        var encryption = new SecretEncryptionService(envVars);
        return new ProviderPageService(
            services.GetRequiredService<IServiceScopeFactory>(),
            fetcher: null!,
            configService: null!,
            envVarService: envVars,
            encryption,
            refreshTrigger: refreshTrigger ?? new TestRefreshTrigger(),
            eventBus: eventBus ?? new AppEventBus(),
            databaseCompaction: databaseCompaction ?? CreateIdleCompactionService(),
            logger: NullLogger<ProviderPageService>.Instance);
    }

    // These tests never compact; the service only needs to exist and report IsRunning == false.
    private static DatabaseCompactionService CreateIdleCompactionService()
    {
        var paths = new RuntimePaths(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        return new DatabaseCompactionService(
            paths,
            new DatabaseStorageService(paths),
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new HeavyWorkGate(),
            new DestructiveOperationLock(),
            new DriveInfoFreeSpaceProvider(),
            new Maintenance.StubHostApplicationLifetime(),
            NullLogger<DatabaseCompactionService>.Instance);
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

    private sealed class TestRefreshTrigger(bool isRefreshing = false) : IRefreshTrigger
    {
        public bool IsRefreshing { get; private set; } = isRefreshing;
        public DateTime? RefreshStartedAt => null;
        public string? CurrentActivity => null;
        public bool TriggerRefresh()
        {
            IsRefreshing = true;
            return true;
        }
        public bool TriggerBuildOnly() => true;
        public List<string> Queued { get; } = [];
        public void QueueBuild() => Queued.Add("build");
        public void QueueRefresh() => Queued.Add("refresh");
        public void QueueProfileUpdate(IReadOnlyCollection<string> profileIds, IReadOnlyCollection<string>? fetchProviderIds = null)
            => Queued.Add($"update {string.Join(' ', profileIds)} fetch {string.Join(' ', fetchProviderIds ?? [])}");
        public void CancelRefresh() => IsRefreshing = false;
    }
}
