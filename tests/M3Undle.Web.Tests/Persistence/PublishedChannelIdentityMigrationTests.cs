using M3Undle.Web.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Persistence;

[TestClass]
public sealed class PublishedChannelIdentityMigrationTests
{
    [TestMethod]
    public async Task Upgrade_KeepsCanonicalChannelsAndTheRowsThatReferenceThem()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
            .Options;

        await using var db = new ApplicationDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync("20261004145849_AddNotificationFoundation");

        // Raw SQL, because the current model no longer matches the older schema.
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO profiles (profile_id, name, output_name, merge_mode, enabled, created_utc, updated_utc)
            VALUES ('profile-1', 'Profile', 'm3undle', 'replace', 1, '2026-01-01', '2026-01-01');
            INSERT INTO canonical_channels (channel_id, profile_id, display_name, channel_number, enabled, is_event, event_policy, created_utc, updated_utc)
            VALUES ('channel-1', 'profile-1', 'Channel One', 100, 1, 0, 'manual', '2026-01-01', '2026-01-01');
            INSERT INTO stream_keys (stream_key, profile_id, channel_id, created_utc, revoked)
            VALUES ('key-1', 'profile-1', 'channel-1', '2026-01-01', 0);
            """);

        await db.Database.MigrateAsync();

        var channel = await db.CanonicalChannels.Include(x => x.StreamKeys).SingleAsync();
        Assert.AreEqual(100, channel.ChannelNumber);
        Assert.IsNull(channel.OriginProviderChannelId);
        Assert.AreEqual("key-1", channel.StreamKeys.Single().Value);
        Assert.AreEqual(0, await db.XtreamIdAssignments.CountAsync());
    }
}
