using M3Undle.Web.Application.Maintenance;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application.Maintenance;

[TestClass]
public sealed class DatabaseStorageStatsTests
{
    private const long Mib = 1024 * 1024;

    private static DatabaseStorageStats Stats(long pageCount, long freelist, long pageSize = 4096)
        => new(pageSize, pageCount, freelist, "NONE", "WAL", pageCount * pageSize, 0);

    [TestMethod]
    public void Bytes_AreDerivedFromPageCounts()
    {
        var stats = Stats(pageCount: 1000, freelist: 250);

        Assert.AreEqual(1000L * 4096, stats.AllocatedBytes);
        Assert.AreEqual(250L * 4096, stats.ReusableBytes);
        Assert.AreEqual(750L * 4096, stats.OccupiedBytes);
        Assert.AreEqual(0.25, stats.ReusableFraction, 1e-9);
    }

    [TestMethod]
    public void EmptyDatabase_DoesNotDivideByZero()
    {
        var stats = Stats(pageCount: 0, freelist: 0);

        Assert.AreEqual(0, stats.ReusableFraction);
        Assert.AreEqual(0, stats.OccupiedBytes);
        Assert.IsFalse(stats.ShouldSuggestCompaction);
        Assert.IsFalse(stats.HasReclaimableSpace);
    }

    [TestMethod]
    public void Suggestion_RequiresBothMinimumBytesAndMinimumFraction()
    {
        // The Onyx deletion from the plan: ~2.29 GB of ~2.69 GB reusable (91%).
        Assert.IsTrue(Stats(pageCount: 657_000, freelist: 600_000).ShouldSuggestCompaction);

        // Plenty of bytes but under half of the file: a big, busy database should not nag.
        Assert.IsFalse(Stats(pageCount: 2_000_000, freelist: 200_000).ShouldSuggestCompaction);

        // Over half of the file but tiny in absolute terms.
        Assert.IsFalse(Stats(pageCount: 1000, freelist: 900).ShouldSuggestCompaction);
    }

    [TestMethod]
    public void Suggestion_ThresholdIsInclusive()
    {
        var pagesFor500Mib = DatabaseStorageStats.SuggestMinReusableBytes / 4096;

        Assert.IsTrue(Stats(pageCount: pagesFor500Mib * 2, freelist: pagesFor500Mib).ShouldSuggestCompaction);
        Assert.IsFalse(Stats(pageCount: pagesFor500Mib * 2, freelist: pagesFor500Mib - 1).ShouldSuggestCompaction);
    }

    [TestMethod]
    public void HasReclaimableSpace_RequiresAtLeastOneMebibyte()
    {
        Assert.IsFalse(Stats(pageCount: 10_000, freelist: (Mib / 4096) - 1).HasReclaimableSpace);
        Assert.IsTrue(Stats(pageCount: 10_000, freelist: Mib / 4096).HasReclaimableSpace);
    }
}
