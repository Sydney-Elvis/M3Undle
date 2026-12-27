using M3Undle.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Tests.Persistence;

[TestClass]
public sealed class LargeCollectionQueryTests
{
    [TestMethod]
    public async Task Contains_MoreIdsThanSqliteVariableLimit_Succeeds()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>();
        options.UseM3UndleSqlite(connection.ConnectionString);
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>(options.Options).UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var seriesIds = Enumerable.Range(1, 40_000).ToList();

        var matches = await db.XtreamSeriesCache.Where(x => seriesIds.Contains(x.SeriesId)).ToListAsync();

        Assert.IsEmpty(matches);
    }
}
