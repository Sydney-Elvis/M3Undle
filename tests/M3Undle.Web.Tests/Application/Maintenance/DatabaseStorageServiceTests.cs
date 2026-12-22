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
}
