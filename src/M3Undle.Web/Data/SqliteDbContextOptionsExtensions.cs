using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Data;

public static class SqliteDbContextOptionsExtensions
{
    /// <summary>
    /// SQLite setup shared by the application and tests. Collections used in queries are sent as
    /// one JSON parameter: the EF Core default of one parameter per value exceeds SQLite's limit
    /// of 32,766 variables on large catalogs.
    /// </summary>
    public static DbContextOptionsBuilder UseM3UndleSqlite(this DbContextOptionsBuilder options, string connectionString)
        => options.UseSqlite(connectionString, sqlite => sqlite.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter));
}
