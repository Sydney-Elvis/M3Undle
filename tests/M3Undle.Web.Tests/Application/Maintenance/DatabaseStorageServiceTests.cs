using M3Undle.Web.Application;
using M3Undle.Web.Application.Maintenance;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application.Maintenance;

[TestClass]
public sealed class DatabaseStorageServiceTests
{
    [TestMethod]
    public async Task GetStatsAsync_AfterLargeDelete_ReportsReusablePagesWhileFileKeepsItsLength()
    {
        await using var fixture = await CompactionFixture.CreateAsync();
        await fixture.InsertFillerAsync(1000);
        await fixture.DeleteFillerAboveAsync(100);

        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);

        Assert.IsGreaterThan(0L, stats.FreelistCount, "Deleted rows must land on the freelist.");
        Assert.IsTrue(stats.HasReclaimableSpace);
        Assert.AreEqual("WAL", stats.JournalMode);
        Assert.AreEqual("NONE", stats.AutoVacuumMode);
        Assert.AreEqual(fixture.FileLength, stats.FileBytes);
        // The file is exactly the allocated pages: nothing has been returned to the host yet.
        Assert.AreEqual(stats.AllocatedBytes, stats.FileBytes);
        Assert.IsGreaterThan(0.5, stats.ReusableFraction);
    }

    [TestMethod]
    public async Task GetStatsAsync_FreshDatabase_HasNoMeaningfulReusableSpace()
    {
        await using var fixture = await CompactionFixture.CreateAsync();

        var stats = await fixture.Storage.GetStatsAsync(CancellationToken.None);

        Assert.IsFalse(stats.HasReclaimableSpace);
        Assert.IsFalse(stats.ShouldSuggestCompaction);
    }

    [TestMethod]
    [DataRow(0, "NONE")]
    [DataRow(1, "FULL")]
    [DataRow(2, "INCREMENTAL")]
    public async Task GetStatsAsync_MapsTheAutoVacuumModeToItsName(int pragmaValue, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), $"m3undle-av-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "m3undle.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                // auto_vacuum must be chosen before the first table exists.
                command.CommandText = $"PRAGMA auto_vacuum={pragmaValue}; CREATE TABLE t (x INTEGER);";
                await command.ExecuteNonQueryAsync();
            }

            var paths = new RuntimePaths(root, dbPath, connectionString, root, root);
            var stats = await new DatabaseStorageService(paths).GetStatsAsync(CancellationToken.None);

            Assert.AreEqual(expected, stats.AutoVacuumMode);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
