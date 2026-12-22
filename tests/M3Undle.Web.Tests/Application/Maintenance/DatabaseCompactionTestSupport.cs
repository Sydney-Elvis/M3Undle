using M3Undle.Web.Application;
using M3Undle.Web.Application.Maintenance;
using M3Undle.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace M3Undle.Web.Tests.Application.Maintenance;

internal sealed class FakeFreeSpaceProvider(long? dataFree = long.MaxValue / 4, long? tempFree = long.MaxValue / 4, bool shared = true) : IFreeSpaceProvider
{
    public long? DataFree { get; set; } = dataFree;
    public long? TempFree { get; set; } = tempFree;
    public bool Shared { get; set; } = shared;
    public string TempDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "m3undle-fake-sqlite-tmp");

    // The first path asked about is the data directory; the temp directory is the other one.
    public long? GetAvailableBytes(string path)
        => string.Equals(Path.GetFullPath(path), Path.GetFullPath(TempDirectory), StringComparison.Ordinal) ? TempFree : DataFree;

    public string GetTempDirectory() => TempDirectory;

    public bool MayShareVolume(string pathA, string pathB) => Shared;
}

internal sealed class StubHostApplicationLifetime : IHostApplicationLifetime
{
    public CancellationToken ApplicationStarted => CancellationToken.None;
    public CancellationToken ApplicationStopping => CancellationToken.None;
    public CancellationToken ApplicationStopped => CancellationToken.None;
    public void StopApplication() { }
}

/// <summary>
/// A real on-disk SQLite database in WAL mode with the application schema plus a bulk table.
/// In-memory databases cannot exercise VACUUM, the WAL or file-size behaviour.
/// </summary>
internal sealed class CompactionFixture : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"m3undle-compact-test-{Guid.NewGuid():N}");
    private readonly ServiceProvider _services;

    public RuntimePaths Paths { get; }
    public HeavyWorkGate HeavyWork { get; } = new();
    public DestructiveOperationLock OperationLock { get; } = new();
    public FakeFreeSpaceProvider FreeSpace { get; } = new();
    public DatabaseStorageService Storage { get; }
    public DatabaseCompactionService Service { get; }

    public string DatabasePath => Paths.DatabasePath;

    private CompactionFixture()
    {
        Directory.CreateDirectory(_root);
        var dbPath = Path.Combine(_root, "m3undle.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
        Paths = new RuntimePaths(_root, dbPath, connectionString, Path.Combine(_root, "logs"), Path.Combine(_root, "snapshots"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Paths);
        services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connectionString));
        services.AddScoped<SqliteBackupService>();
        _services = services.BuildServiceProvider();

        Storage = new DatabaseStorageService(Paths);
        Service = new DatabaseCompactionService(
            Paths,
            Storage,
            _services.GetRequiredService<IServiceScopeFactory>(),
            HeavyWork,
            OperationLock,
            FreeSpace,
            new StubHostApplicationLifetime(),
            NullLogger<DatabaseCompactionService>.Instance);
    }

    public static async Task<CompactionFixture> CreateAsync()
    {
        var fixture = new CompactionFixture();
        await using var scope = fixture._services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync();
        await ExecuteAsync(fixture, "PRAGMA journal_mode=WAL;");
        await ExecuteAsync(fixture, "CREATE TABLE filler (id INTEGER PRIMARY KEY, payload BLOB NOT NULL);");
        return fixture;
    }

    /// <summary>Inserts <paramref name="rows"/> rows of ~4 KiB, so the file grows measurably.</summary>
    public async Task InsertFillerAsync(int rows)
    {
        await using var connection = new SqliteConnection(Paths.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO filler (payload) VALUES ($p);";
        var parameter = command.Parameters.Add("$p", SqliteType.Blob);
        var payload = new byte[4000];
        for (var i = 0; i < rows; i++)
        {
            Random.Shared.NextBytes(payload);
            parameter.Value = payload;
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    /// <summary>Deletes every row whose id is above <paramref name="keepUpToId"/>, leaving freelist pages behind.</summary>
    public async Task DeleteFillerAboveAsync(int keepUpToId)
    {
        await ExecuteAsync(this, $"DELETE FROM filler WHERE id > {keepUpToId};");
        // Fold the WAL into the main file so file length reflects the pre-compaction state.
        await ExecuteAsync(this, "PRAGMA wal_checkpoint(TRUNCATE);");
    }

    public async Task<long> CountFillerAsync()
    {
        await using var connection = new SqliteConnection(Paths.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM filler;";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public IServiceScopeFactory ScopeFactory => _services.GetRequiredService<IServiceScopeFactory>();

    public long FileLength => new FileInfo(DatabasePath).Length;

    /// <summary>
    /// A second service instance over the same files — stands in for an application restart, or,
    /// with a <paramref name="scopeFactory"/> that blocks, a run that stays "in progress" deterministically.
    /// </summary>
    public DatabaseCompactionService CreateSiblingService(IServiceScopeFactory? scopeFactory = null) => new(
        Paths,
        Storage,
        scopeFactory ?? _services.GetRequiredService<IServiceScopeFactory>(),
        HeavyWork,
        OperationLock,
        FreeSpace,
        new StubHostApplicationLifetime(),
        NullLogger<DatabaseCompactionService>.Instance);

    public string[] CheckpointFiles()
    {
        var backups = Path.Combine(Paths.DataDirectory, "backups");
        return Directory.Exists(backups) ? Directory.GetFiles(backups, "m3undle-precompact-*.db") : [];
    }

    private static async Task ExecuteAsync(CompactionFixture fixture, string sql)
    {
        await using var connection = new SqliteConnection(fixture.Paths.DatabaseConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Service.WhenIdleAsync();
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}


/// <summary>
/// Wraps a real scope factory but parks the first caller until released. The compaction run
/// asks for a scope as its first step, so this holds a started run in a stable "running" state.
/// </summary>
internal sealed class BlockingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
{
    private readonly ManualResetEventSlim _release = new(false);
    private readonly ManualResetEventSlim _entered = new(false);

    public bool WaitUntilEntered(TimeSpan timeout) => _entered.Wait(timeout);

    public void Release() => _release.Set();

    public IServiceScope CreateScope()
    {
        _entered.Set();
        _release.Wait();
        return inner.CreateScope();
    }
}


/// <summary>Scope factory that fails on first use, to drive the run's failure path without corrupting anything.</summary>
internal sealed class ThrowingScopeFactory : IServiceScopeFactory
{
    public IServiceScope CreateScope() => throw new InvalidOperationException("Simulated failure creating the recovery checkpoint.");
}
