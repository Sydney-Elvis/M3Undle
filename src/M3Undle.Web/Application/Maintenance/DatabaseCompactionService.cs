using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using M3Undle.Web.Data;
using M3Undle.Web.Observability.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application.Maintenance;

/// <summary>
/// Manual, admin-triggered SQLite compaction (<c>VACUUM</c>) that returns pages freed by large
/// deletes (typically a deleted provider) to the filesystem. Singleton: it owns the single-run
/// state, and the run itself executes on a detached task so it survives the HTTP request or
/// Blazor circuit that started it.
/// </summary>
/// <remarks>
/// <para>
/// Exclusivity reuses existing primitives rather than adding a new gate:
/// <see cref="DestructiveOperationLock"/> excludes backup, restore and key rotation, and
/// <see cref="HeavyWorkGate"/> is already held by both snapshot-refresh paths and by each
/// background Series-expansion round, so holding it blocks them. Conflicts are rejected, not queued.
/// </para>
/// <para>
/// The compaction connection is dedicated and sets <c>temp_store=FILE</c>. Every application
/// connection runs <c>temp_store=MEMORY</c>; SQLite rebuilds the database into a transient
/// database during <c>VACUUM</c>, and that must not be held in RAM for a multi-GB file.
/// </para>
/// </remarks>
public sealed class DatabaseCompactionService(
    RuntimePaths runtimePaths,
    DatabaseStorageService storage,
    IServiceScopeFactory scopeFactory,
    HeavyWorkGate heavyWorkGate,
    DestructiveOperationLock destructiveOperationLock,
    IFreeSpaceProvider freeSpace,
    IHostApplicationLifetime lifetime,
    ILogger<DatabaseCompactionService> logger)
{
    public const string OperationName = "database-compaction";

    private const long SpaceMarginBytes = 64L * 1024 * 1024;
    private static readonly TimeSpan HeavyGateWait = TimeSpan.FromSeconds(2);
    private const int VacuumLockWaitSeconds = 300;
    private const int CheckpointAttempts = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private int _running;
    private int _completedRuns;
    private volatile string? _phase;
    private long _startedTicks;
    private Task _currentRun = Task.CompletedTask;

    private string ResultPath => Path.Combine(runtimePaths.DataDirectory, "database-compaction.json");

    public bool IsRunning => Volatile.Read(ref _running) == 1;

    /// <summary>
    /// Increments each time a run finishes (success or failure), after <see cref="IsRunning"/> has
    /// cleared. Lets pollers notice a run that started and finished between two ticks — a small
    /// database compacts in well under a second — which watching <see cref="IsRunning"/> alone misses.
    /// </summary>
    public int CompletedRuns => Volatile.Read(ref _completedRuns);

    /// <summary>Completes when the current run (if any) has fully finished and released its locks.</summary>
    public Task WhenIdleAsync() => Volatile.Read(ref _currentRun);

    public DatabaseCompactionStatus GetStatus()
    {
        var running = IsRunning;
        var last = ReadLastResult();

        // A Running marker with no live run means the process stopped mid-compaction. SQLite's
        // journaling leaves the original intact, but never present it as a success.
        if (!running && last is { Outcome: CompactionOutcome.Running })
        {
            last = last with
            {
                Outcome = CompactionOutcome.Interrupted,
                Message = "The application stopped while a compaction was running. The database was not changed by an incomplete rebuild; review the Database section and try again.",
            };
        }

        var startedUtc = running ? new DateTime(Interlocked.Read(ref _startedTicks), DateTimeKind.Utc) : (DateTime?)null;
        return new DatabaseCompactionStatus(running, running ? _phase : null, startedUtc, last);
    }

    /// <summary>
    /// Validates exclusivity and preflight synchronously, then hands the run to a background
    /// task. Anything that prevents the run is reported here, before the database is touched.
    /// </summary>
    public async Task<CompactionStartResult> TryStartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return Rejected("A database compaction is already running.");

        IDisposable? operationLock = null;
        IDisposable? heavyWork = null;
        var handedOff = false;
        try
        {
            if (!destructiveOperationLock.TryAcquire(OperationName, out operationLock))
                return Rejected($"Another destructive operation ({destructiveOperationLock.CurrentOperation}) is in progress. Try again once it completes.");

            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                wait.CancelAfter(HeavyGateWait);
                try
                {
                    heavyWork = await heavyWorkGate.AcquireAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return Rejected("A snapshot refresh or background Series sync is running. Try again once it finishes.");
                }
            }

            var before = await storage.GetStatsAsync(cancellationToken);
            if (!before.HasReclaimableSpace)
                return new CompactionStartResult(CompactionStartOutcome.NothingToReclaim, "There is no meaningful reusable space to reclaim.");

            var spaceError = CheckFreeSpace(before);
            if (spaceError is not null)
                return Rejected(spaceError);

            var startedUtc = DateTime.UtcNow;
            Interlocked.Exchange(ref _startedTicks, startedUtc.Ticks);
            _phase = "Starting";
            WriteResult(new DatabaseCompactionResult(
                CompactionOutcome.Running, startedUtc, null, before.FileBytes, before.FileBytes, before.ReusableBytes, null));

            var op = operationLock;
            var heavy = heavyWork;
            handedOff = true;
            Volatile.Write(ref _currentRun, Task.Run(() => RunAsync(before, startedUtc, op!, heavy!), CancellationToken.None));
            return new CompactionStartResult(CompactionStartOutcome.Started, "Database compaction started.");
        }
        finally
        {
            if (!handedOff)
            {
                heavyWork?.Dispose();
                operationLock?.Dispose();
                Volatile.Write(ref _running, 0);
            }
        }
    }

    private async Task RunAsync(DatabaseStorageStats before, DateTime startedUtc, IDisposable operationLock, IDisposable heavyWork)
    {
        var stopping = lifetime.ApplicationStopping;
        string? checkpointPath = null;
        var vacuumStarted = false;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            logger.LogInformation(
                "Database compaction started: {FileBytes} bytes on disk, {ReusableBytes} reusable ({ReusablePercent:P0}).",
                before.FileBytes, before.ReusableBytes, before.ReusableFraction);

            _phase = "Creating recovery checkpoint";
            checkpointPath = Path.Combine(
                runtimePaths.DataDirectory, "backups",
                $"m3undle-precompact-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}.db");
            Directory.CreateDirectory(Path.GetDirectoryName(checkpointPath)!);
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var backup = scope.ServiceProvider.GetRequiredService<SqliteBackupService>();
                await backup.VacuumIntoAsync(checkpointPath, stopping);
            }
            RestrictToOwner(checkpointPath);

            _phase = "Checking database integrity";
            await EnsureQuickCheckOkAsync(stopping);

            // Past this point the shutdown token is deliberately ignored: interrupting a
            // rebuild at an arbitrary storage phase is worse than letting it finish.
            _phase = "Compacting database";
            vacuumStarted = true;
            await VacuumAndCheckpointAsync();

            _phase = "Verifying";
            await EnsureQuickCheckOkAsync(CancellationToken.None);
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                _ = await db.Providers.AsNoTracking().CountAsync(CancellationToken.None);
            }

            var after = await storage.GetStatsAsync(CancellationToken.None);
            var completedUtc = DateTime.UtcNow;
            var result = new DatabaseCompactionResult(
                CompactionOutcome.Succeeded, startedUtc, completedUtc, before.FileBytes, after.FileBytes, before.ReusableBytes, null);
            WriteResult(result);
            TryDelete(checkpointPath);

            logger.LogInformation(
                "Database compaction completed in {Seconds:0.0}s: {Before} -> {After} bytes ({Reclaimed} reclaimed).",
                stopwatch.Elapsed.TotalSeconds, before.FileBytes, after.FileBytes, result.ReclaimedBytes);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException
                ? "Compaction was cancelled by application shutdown before the rebuild started; the database was not changed."
                : ex.Message;
            if (vacuumStarted && checkpointPath is not null)
                message += $" A copy taken before compaction was kept at {checkpointPath}.";
            else if (checkpointPath is not null)
                TryDelete(checkpointPath);

            WriteResult(new DatabaseCompactionResult(
                CompactionOutcome.Failed, startedUtc, DateTime.UtcNow, before.FileBytes, FileLength(runtimePaths.DatabasePath), before.ReusableBytes, message));
            logger.LogError(ex, "Database compaction failed (rebuild started: {VacuumStarted}).", vacuumStarted);
        }
        finally
        {
            _phase = null;
            heavyWork.Dispose();
            operationLock.Dispose();
            Volatile.Write(ref _running, 0);
            Interlocked.Increment(ref _completedRuns);
        }
    }

    private async Task VacuumAndCheckpointAsync()
    {
        await using var connection = new SqliteConnection(runtimePaths.DatabaseConnectionString);
        await connection.OpenAsync(CancellationToken.None);

        await ExecuteAsync(connection, "PRAGMA temp_store=FILE;", timeoutSeconds: 30);
        // CommandTimeout bounds only the wait for a lock held by another writer; it does not
        // limit how long the rebuild itself may take.
        await ExecuteAsync(connection, "VACUUM;", VacuumLockWaitSeconds);

        // In WAL mode the rebuilt content lands in the WAL; the main file shrinks only once it
        // is checkpointed. Idle pooled readers can briefly make TRUNCATE report busy.
        for (var attempt = 1; attempt <= CheckpointAttempts; attempt++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            command.CommandTimeout = 30;
            await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
            var busy = await reader.ReadAsync(CancellationToken.None) && reader.GetInt64(0) != 0;
            if (!busy)
                return;

            if (attempt < CheckpointAttempts)
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
        }

        logger.LogWarning("WAL checkpoint after compaction stayed busy; the database file will shrink at the next checkpoint.");
    }

    private async Task EnsureQuickCheckOkAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(runtimePaths.DatabaseConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var lines = new List<string>();
        while (await reader.ReadAsync(cancellationToken) && lines.Count < 5)
            lines.Add(reader.GetString(0));

        if (lines.Count != 1 || !string.Equals(lines[0], "ok", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Database integrity check failed: " + string.Join("; ", lines));
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, int timeoutSeconds)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeoutSeconds;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    /// <summary>
    /// Bytes that must be free before compaction starts. SQLite documents up to twice the
    /// database size for VACUUM; the rebuilt size is the <em>occupied</em> estimate, not the
    /// allocated size, so a mostly-free database needs far less than its file length suggests.
    /// </summary>
    internal static (long DataVolumeBytes, long TempVolumeBytes) CalculateRequiredBytes(DatabaseStorageStats stats)
    {
        // Data volume: recovery checkpoint (~occupied) + WAL growth while the rebuild is copied back (~occupied).
        // Temp volume: SQLite's transient rebuilt database (~occupied).
        return (2 * stats.OccupiedBytes + SpaceMarginBytes, stats.OccupiedBytes + SpaceMarginBytes);
    }

    private string? CheckFreeSpace(DatabaseStorageStats stats)
    {
        var (dataNeeded, tempNeeded) = CalculateRequiredBytes(stats);
        var dataDirectory = runtimePaths.DataDirectory;
        var tempDirectory = freeSpace.GetTempDirectory();

        var dataFree = freeSpace.GetAvailableBytes(dataDirectory);
        var tempFree = freeSpace.GetAvailableBytes(tempDirectory);
        if (dataFree is null || tempFree is null)
            return "Free disk space could not be determined for the data or temporary directory, so compaction was not started.";

        // When the two directories may share a volume (always assumed off Windows), their needs add up.
        var sharedVolume = freeSpace.MayShareVolume(dataDirectory, tempDirectory);
        var dataRequired = sharedVolume ? dataNeeded + tempNeeded : dataNeeded;

        if (dataFree < dataRequired)
        {
            return $"Not enough free disk space on the data volume: about {ResourceFactsPresentation.FormatBytes(dataRequired)} is needed " +
                   $"(a pre-compaction copy plus rebuild space) but {ResourceFactsPresentation.FormatBytes(dataFree.Value)} is available.";
        }

        if (tempFree < tempNeeded)
        {
            return $"Not enough free disk space in the temporary directory ({tempDirectory}): about {ResourceFactsPresentation.FormatBytes(tempNeeded)} " +
                   $"is needed but {ResourceFactsPresentation.FormatBytes(tempFree.Value)} is available. Set SQLITE_TMPDIR to a larger volume.";
        }

        return null;
    }

    private DatabaseCompactionResult? ReadLastResult()
    {
        try
        {
            return File.Exists(ResultPath)
                ? JsonSerializer.Deserialize<DatabaseCompactionResult>(File.ReadAllText(ResultPath), JsonOptions)
                : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not read the last database compaction result.");
            return null;
        }
    }

    private void WriteResult(DatabaseCompactionResult result)
    {
        try
        {
            Directory.CreateDirectory(runtimePaths.DataDirectory);
            var tempPath = ResultPath + ".tmp";
            File.WriteAllBytes(tempPath, JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions));
            File.Move(tempPath, ResultPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not persist the database compaction result.");
        }
    }

    private static void RestrictToOwner(string path)
    {
        // The checkpoint is a full database copy (password hashes, encrypted secrets).
        if (!OperatingSystem.IsWindows() && File.Exists(path))
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete the pre-compaction copy at {Path}.", path);
        }
    }

    private static long FileLength(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static CompactionStartResult Rejected(string message)
        => new(CompactionStartOutcome.Rejected, message);
}
