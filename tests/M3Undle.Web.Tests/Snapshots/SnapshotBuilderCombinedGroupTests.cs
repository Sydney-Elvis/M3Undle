using M3Undle.Web.Application;

namespace M3Undle.Web.Tests.Snapshots;

[TestClass]
public sealed class SnapshotBuilderCombinedGroupTests
{
    [TestMethod]
    public void CombinedGroup_MemberWithoutStartNumber_UsesTheOtherMembersStartNumber()
    {
        var groups = new Dictionary<string, SnapshotBuilder.GroupFilterConfig>(StringComparer.Ordinal)
        {
            // The member added later comes first and has no start number of its own.
            ["Raw A"] = Filter("filter-a", startNumber: null),
            ["Raw B"] = Filter("filter-b", startNumber: 150),
        };

        var result = SnapshotBuilder.BuildChannelIndex(
            [Channel("A", "Raw A"), Channel("B", "Raw B")],
            "p1",
            groups,
            new Dictionary<string, Dictionary<string, SnapshotBuilder.ChannelOverride>>(StringComparer.Ordinal),
            includeVod: false,
            includeSeries: false);

        CollectionAssert.AreEqual(new int?[] { 150, 151 }, result.Select(x => x.TvgChno).ToArray());
    }

    private static SnapshotBuilder.GroupFilterConfig Filter(string id, int? startNumber)
        => new(id, "nfl", startNumber, null, null,
               LineupReviewSemantics.GroupModeAutoUpdate, LineupReviewSemantics.TrackingPolicyReview, null);

    private static SnapshotBuilder.ChannelBuildData Channel(string name, string group)
        => new(name, null, name, $"http://stream/{name}", "live", group, null, null, null);
}
