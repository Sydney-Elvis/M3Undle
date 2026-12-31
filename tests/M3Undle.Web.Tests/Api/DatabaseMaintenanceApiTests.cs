using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using M3Undle.Web.Application;
using M3Undle.Web.Application.Maintenance;
using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Tests.Application.Maintenance;
using M3Undle.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Api;

// The host reads process-wide environment variables (encryption key, UI authentication), so this must not run alongside other tests.
[TestClass]
[DoNotParallelize]
public sealed class DatabaseMaintenanceApiTests
{
    private const string Root = "/api/v1/maintenance/database";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class EnvScope : IDisposable
    {
        private readonly Dictionary<string, string?> _previous = [];

        public EnvScope(params (string Name, string? Value)[] values)
        {
            foreach (var (name, value) in values)
            {
                _previous[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previous)
                Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static EnvScope OpenInstance() => new(
        ("M3UNDLE_ENCRYPTION_KEY", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))),
        ("M3UNDLE_ENCRYPTION_KEYS", null),
        ("M3UNDLE_AUTH_ENABLED", "false"));

    [TestMethod]
    public async Task Get_OnAFreshDatabase_ReportsStorageFactsAndNoCompaction()
    {
        using var env = OpenInstance();
        await using var factory = new MaintenanceFactory();
        using var client = factory.CreateIsolatedClient();

        var body = await client.GetFromJsonAsync<DatabaseMaintenanceResponse>(Root, Web);

        Assert.IsNotNull(body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.Storage.JournalMode));
        Assert.AreEqual("NONE", body.Storage.AutoVacuumMode);
        Assert.IsGreaterThan(0L, body.Storage.FileBytes + body.Storage.WalBytes);
        Assert.IsFalse(body.Storage.CompactionSuggested);
        Assert.IsFalse(body.Compaction.IsRunning);
        Assert.IsNull(body.Compaction.LastResult);
    }

    [TestMethod]
    public async Task Post_WhenThereIsNothingToReclaim_Returns200NotAccepted()
    {
        using var env = OpenInstance();
        await using var factory = new MaintenanceFactory();
        using var client = factory.CreateIsolatedClient();

        using var response = await client.PostAsync($"{Root}/compact", content: null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "202 means a run was started; nothing was.");
        var body = await response.Content.ReadFromJsonAsync<StartCompactionResponse>(Web);
        StringAssert.Contains(body!.Message, "no meaningful reusable space");
    }

    [TestMethod]
    public async Task Post_WhenAnotherDestructiveOperationIsRunning_Returns409NamingIt()
    {
        using var env = OpenInstance();
        await using var factory = new MaintenanceFactory();
        using var client = factory.CreateIsolatedClient();
        var operationLock = factory.Services.GetRequiredService<DestructiveOperationLock>();
        Assert.IsTrue(operationLock.TryAcquire("portable-backup", out var held));

        try
        {
            using var response = await client.PostAsync($"{Root}/compact", content: null);

            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "portable-backup");
        }
        finally
        {
            held!.Dispose();
        }
    }

    [TestMethod]
    public async Task Endpoints_WhenUiAuthenticationIsEnabled_RejectAnonymousCallers()
    {
        using var env = new EnvScope(
            ("M3UNDLE_ENCRYPTION_KEY", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))),
            ("M3UNDLE_ENCRYPTION_KEYS", null),
            ("M3UNDLE_AUTH_ENABLED", "true"),
            ("M3UNDLE_ADMIN_USER", "admin@example.com"),
            ("M3UNDLE_ADMIN_PASSWORD", "Correct-Horse-Battery-9!"));
        await using var factory = new MaintenanceFactory();
        using var client = factory.CreateIsolatedClient();

        using var read = await client.GetAsync(Root);
        using var write = await client.PostAsync($"{Root}/compact", content: null);

        Assert.IsTrue(read.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect or HttpStatusCode.Forbidden, $"GET got {read.StatusCode}");
        Assert.IsTrue(write.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Redirect or HttpStatusCode.Forbidden, $"POST got {write.StatusCode}");
    }

    [TestMethod]
    public async Task ARunningCompaction_BlocksProviderDeleteOverTheRestApi_ThenAllowsItAfterwards()
    {
        using var env = OpenInstance();
        await using var factory = new MaintenanceFactory(blockCompaction: true);
        using var client = factory.CreateIsolatedClient();
        var providerId = await factory.SeedProviderAndReclaimableSpaceAsync();

        using var started = await client.PostAsync($"{Root}/compact", content: null);
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync());
        Assert.IsTrue(factory.Blocking!.WaitUntilEntered(TimeSpan.FromSeconds(15)), "The run never reached its first step.");

        var running = await client.GetFromJsonAsync<DatabaseMaintenanceResponse>(Root, Web);
        Assert.IsTrue(running!.Compaction.IsRunning);
        Assert.IsNotNull(running.Compaction.Phase);

        // Regression: the REST endpoint has its own delete implementation and must honour the same guard
        // as the UI's ProviderPageService, or a delete would race the rebuild.
        using var deleteWhileRunning = await client.DeleteAsync($"/api/v1/providers/{providerId}");
        Assert.AreEqual(HttpStatusCode.Conflict, deleteWhileRunning.StatusCode);
        StringAssert.Contains(await deleteWhileRunning.Content.ReadAsStringAsync(), "compaction");
        Assert.AreEqual(1, await factory.CountProvidersAsync(), "The provider must still exist.");

        using var secondStart = await client.PostAsync($"{Root}/compact", content: null);
        Assert.AreEqual(HttpStatusCode.Conflict, secondStart.StatusCode);

        factory.Blocking.Release();
        await factory.Services.GetRequiredService<DatabaseCompactionService>().WhenIdleAsync();

        var finished = await client.GetFromJsonAsync<DatabaseMaintenanceResponse>(Root, Web);
        Assert.IsFalse(finished!.Compaction.IsRunning);
        Assert.AreEqual("Succeeded", finished.Compaction.LastResult?.Outcome, finished.Compaction.LastResult?.Message);
        Assert.IsGreaterThan(0L, finished.Compaction.LastResult!.ReclaimedBytes);

        using var deleteAfter = await client.DeleteAsync($"/api/v1/providers/{providerId}");
        Assert.AreEqual(HttpStatusCode.NoContent, deleteAfter.StatusCode);
    }

    private sealed class MaintenanceFactory(bool blockCompaction = false) : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly string _tempDataDir = Path.Combine(Path.GetTempPath(), $"m3undle-dbmaint-api-{Guid.NewGuid():N}");

        public BlockingScopeFactory? Blocking { get; private set; }

        /// <summary>
        /// Creates the client and refuses to continue unless the host's database really is the temp one.
        /// A mismatch would let these tests compact whatever database RuntimePaths resolved to.
        /// </summary>
        public HttpClient CreateIsolatedClient()
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var paths = Services.GetRequiredService<RuntimePaths>();
            if (!Path.GetFullPath(paths.DatabasePath).StartsWith(Path.GetFullPath(_tempDataDir), StringComparison.Ordinal))
            {
                client.Dispose();
                throw new InvalidOperationException(
                    $"Test host is not isolated: RuntimePaths.DatabasePath is '{paths.DatabasePath}', expected it under '{_tempDataDir}'.");
            }
            return client;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_tempDataDir);
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["M3Undle:Paths:DataDirectory"] = _tempDataDir }));

            builder.ConfigureTestServices(services =>
            {
                services.RunWithoutPasswords();
                var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(DbContextOptions<ApplicationDbContext>));
                if (descriptor is not null)
                    services.Remove(descriptor);

                var connectionString = WebApplicationFactoryTestCleanup.CreateSqliteConnectionString(_tempDataDir);
                services.AddDbContext<ApplicationDbContext>(options =>
                    options.UseSqlite(connectionString)
                           .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));

                // RuntimePaths is resolved at CreateBuilder time, before this factory's in-memory
                // configuration applies, so by default it points at the machine's real per-user data
                // directory. The maintenance services open that database directly, so without this
                // override these tests would run VACUUM against a developer's real database.
                services.RemoveAll<RuntimePaths>();
                services.AddSingleton(new RuntimePaths(
                    DataDirectory: _tempDataDir,
                    DatabasePath: Path.Combine(_tempDataDir, "m3undle.db"),
                    DatabaseConnectionString: connectionString,
                    LogDirectory: Path.Combine(_tempDataDir, "logs"),
                    SnapshotDirectory: Path.Combine(_tempDataDir, "snapshots")));

                if (blockCompaction)
                {
                    // Park the run on its first step so the "running" state is stable for assertions.
                    services.RemoveAll<DatabaseCompactionService>();
                    services.AddSingleton(sp =>
                    {
                        Blocking = new BlockingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>());
                        return new DatabaseCompactionService(
                            sp.GetRequiredService<RuntimePaths>(),
                            sp.GetRequiredService<DatabaseStorageService>(),
                            Blocking,
                            sp.GetRequiredService<HeavyWorkGate>(),
                            sp.GetRequiredService<DestructiveOperationLock>(),
                            sp.GetRequiredService<IFreeSpaceProvider>(),
                            sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                            sp.GetRequiredService<ILogger<DatabaseCompactionService>>());
                    });
                }
            });
        }

        /// <summary>Adds one provider and enough deleted filler rows that compaction has something to reclaim.</summary>
        public async Task<string> SeedProviderAndReclaimableSpaceAsync()
        {
            // Resolving the service creates the blocking scope factory before any request needs it.
            _ = Services.GetRequiredService<DatabaseCompactionService>();

            var providerId = Guid.NewGuid().ToString();
            await using (var scope = Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var now = DateTime.UtcNow;
                db.Providers.Add(new Provider
                {
                    ProviderId = providerId,
                    Name = "Maintenance Test Provider",
                    Enabled = true,
                    PlaylistUrl = "https://example.test/playlist.m3u",
                    TimeoutSeconds = 120,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                });
                await db.SaveChangesAsync();
            }

            await using var connection = new SqliteConnection(WebApplicationFactoryTestCleanup.CreateSqliteConnectionString(_tempDataDir));
            await connection.OpenAsync();
            await using (var create = connection.CreateCommand())
            {
                create.CommandText = "CREATE TABLE filler (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);";
                await create.ExecuteNonQueryAsync();
            }

            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync())
            {
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO filler (payload) VALUES ($p);";
                var parameter = insert.Parameters.Add("$p", SqliteType.Blob);
                var payload = new byte[4000];
                for (var i = 0; i < 3000; i++)
                {
                    Random.Shared.NextBytes(payload);
                    parameter.Value = payload;
                    await insert.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.CommandText = "DELETE FROM filler WHERE id > 300; PRAGMA wal_checkpoint(TRUNCATE);";
                await delete.ExecuteNonQueryAsync();
            }

            return providerId;
        }

        public async Task<int> CountProvidersAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Providers.CountAsync();
        }

        public override async ValueTask DisposeAsync()
        {
            Blocking?.Release();
            await base.DisposeAsync();
            await WebApplicationFactoryTestCleanup.DeleteDirectoryWhenUnlockedAsync(_tempDataDir);
        }
    }
}
