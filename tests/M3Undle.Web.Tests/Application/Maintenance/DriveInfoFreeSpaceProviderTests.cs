using M3Undle.Web.Application.Maintenance;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Application.Maintenance;

[TestClass]
public sealed class DriveInfoFreeSpaceProviderTests
{
    [TestMethod]
    public void GetAvailableBytes_ForAnExistingDirectory_ReportsPositiveFreeSpace()
    {
        var free = new DriveInfoFreeSpaceProvider().GetAvailableBytes(Path.GetTempPath());

        Assert.IsNotNull(free, "The real provider must be able to answer for the temp directory, or preflight would always fail closed.");
        Assert.IsGreaterThan(0L, free.Value);
    }

    [TestMethod]
    public void GetAvailableBytes_ForAPathThatDoesNotExist_ReturnsNullInsteadOfThrowing()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"m3undle-missing-{Guid.NewGuid():N}", "nested");

        // Unknown space must come back as null (not throw, not 0) so preflight refuses with a clear message.
        Assert.IsNull(new DriveInfoFreeSpaceProvider().GetAvailableBytes(missing));
    }

    [TestMethod]
    public void GetTempDirectory_ReturnsAnExistingDirectory()
    {
        Assert.IsTrue(Directory.Exists(new DriveInfoFreeSpaceProvider().GetTempDirectory()));
    }

    [TestMethod]
    public void MayShareVolume_ForTwoPathsOnTheSameVolume_IsTrue()
    {
        var provider = new DriveInfoFreeSpaceProvider();

        Assert.IsTrue(provider.MayShareVolume(Path.GetTempPath(), Path.Combine(Path.GetTempPath(), "other")),
            "Unsure or equal must be reported as shared: that only makes preflight more conservative.");
    }
}
