using Microsoft.Data.Sqlite;

namespace M3Undle.Web.Application.Maintenance;

/// <summary>
/// Reads SQLite page-allocation statistics on a short-lived connection of its own. Every
/// pragma used here is a cheap header read, so it is safe to call from UI refreshes.
/// </summary>
public sealed class DatabaseStorageService(RuntimePaths runtimePaths)
{
    public async Task<DatabaseStorageStats> GetStatsAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(runtimePaths.DatabaseConnectionString);
        await connection.OpenAsync(cancellationToken);

        var pageSize = await ReadInt64Async(connection, "PRAGMA page_size;", cancellationToken);
        var pageCount = await ReadInt64Async(connection, "PRAGMA page_count;", cancellationToken);
        var freelistCount = await ReadInt64Async(connection, "PRAGMA freelist_count;", cancellationToken);
        var autoVacuum = await ReadInt64Async(connection, "PRAGMA auto_vacuum;", cancellationToken);
        var journalMode = await ReadStringAsync(connection, "PRAGMA journal_mode;", cancellationToken);

        return new DatabaseStorageStats(
            PageSize: pageSize,
            PageCount: pageCount,
            FreelistCount: freelistCount,
            AutoVacuumMode: autoVacuum switch { 0 => "NONE", 1 => "FULL", 2 => "INCREMENTAL", _ => autoVacuum.ToString() },
            JournalMode: journalMode.ToUpperInvariant(),
            FileBytes: FileLength(runtimePaths.DatabasePath),
            WalBytes: FileLength(runtimePaths.DatabasePath + "-wal"));
    }

    private static long FileLength(string path)
        => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static async Task<long> ReadInt64Async(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct) ?? 0L, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<string> ReadStringAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }
}
