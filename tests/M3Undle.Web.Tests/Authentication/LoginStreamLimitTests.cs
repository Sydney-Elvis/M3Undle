using M3Undle.Web.Security;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Authentication;

[TestClass]
public sealed class LoginStreamLimitTests
{
    private const string Home = "192.0.2.1";
    private const string Away = "198.51.100.7";

    [TestMethod]
    public void Live_EachConnectionCounts_AndEndsWithIt()
    {
        var test = new Harness();
        var first = test.Live("news", Home);
        Assert.IsNotNull(first);
        Assert.IsNull(test.Live("news", Home), "A second device on the same channel is a second stream.");
        Assert.IsNotNull(test.Live("news", Home, login: "other"), "Another login has its own limit.");

        test.Advance(3600);
        Assert.IsNull(test.Live("sports", Away), "A connection counts for as long as it is open.");
        first.Dispose();
        first.Dispose();
        Assert.IsEmpty(test.Activity.Streams("tv"));
        Assert.IsNotNull(test.Live("sports", Away));
    }

    [TestMethod]
    public void ZeroIsUnlimited_AndALoweredLimitLeavesPlayingStreamsAlone()
    {
        var test = new Harness();
        for (var i = 0; i < 5; i++)
            Assert.IsNotNull(test.Live($"channel-{i}", Home, limit: 0));

        Assert.IsNull(test.Live("more", Home, limit: 2));
        Assert.IsFalse(test.Hls("more", Home, limit: 2));
        Assert.HasCount(5, test.Activity.Streams("tv"));
    }

    [TestMethod]
    public void Movie_SeveralConnectionsOfOnePlayerAreOneStream_AlsoWhileItSeeks()
    {
        var test = new Harness();
        var first = test.Movie("film", Home)!;
        var second = test.Movie("film", Home);
        Assert.IsNotNull(second);
        Assert.HasCount(1, test.Activity.Streams("tv"));

        first.Dispose();
        second.Dispose();
        test.Advance(5);
        Assert.IsNull(test.Movie("other", Away), "The viewer is only seeking or buffering.");
        Assert.IsNotNull(test.Movie("film", Home));
    }

    [TestMethod]
    public void Hls_StopsCountingSoonAfterTheLastRequest()
    {
        var test = new Harness();
        Assert.IsTrue(test.Hls("news", Home));
        Assert.IsFalse(test.Hls("sports", Away));

        test.Advance(LoginActivity.IdleAfter.TotalSeconds);
        Assert.IsTrue(test.Hls("sports", Away));
        Assert.IsFalse(test.Hls("news", Home), "The first viewer paused too long and lost its place.");
    }

    [TestMethod]
    public void Hls_ChangingChannels_WorksAtOnce_BackAndForth()
    {
        var test = new Harness();
        foreach (var channel in new[] { "news", "sports", "films", "kids", "news", "sports", "films" })
        {
            test.Advance(1);
            for (var poll = 0; poll < 3; poll++, test.Advance(2))
                Assert.IsTrue(test.Hls(channel, Home), channel);
            Assert.AreEqual(channel, test.Activity.Streams("tv").Single().Title);
        }
    }

    [TestMethod]
    public void Hls_TwoDevicesAtOneAddress_TheFirstGoesOn_TheSecondIsRefused()
    {
        var test = new Harness();
        Assert.IsTrue(test.Hls("news", Home));
        test.Advance(5);
        var refused = 0;
        for (var second = 0; second < 240; second += 2, test.Advance(2))
        {
            Assert.IsTrue(test.Hls("news", Home), $"The first device was refused after {second} s.");
            var played = test.Hls("sports", Home);
            if (second >= 30)
                Assert.IsFalse(played, $"The second device still plays after {second} s.");
            refused += played ? 0 : 1;
        }

        Assert.IsGreaterThan(100, refused);
        Assert.IsFalse(test.Hls("films", Home), "Another channel on the second device makes no difference.");
        test.Advance(LoginActivity.IdleAfter.TotalSeconds);
        Assert.IsTrue(test.Hls("films", Home), "The first device has stopped.");
    }

    [TestMethod]
    public void MovieStartedOnASecondDeviceAtOneAddress_IsStopped_WhenTheFirstIsStillWatching()
    {
        var test = new Harness();
        Assert.IsTrue(test.Hls("news", Home));
        test.Advance(2);
        var stopped = false;
        Assert.IsNotNull(test.Movie("film", Home, abort: () => stopped = true), "It looks like the viewer went from a channel to a movie.");

        test.Advance(2);
        Assert.IsTrue(test.Hls("news", Home), "Could be the channel's last request.");
        Assert.IsFalse(stopped);
        test.Advance(2);
        Assert.IsTrue(test.Hls("news", Home));
        Assert.IsTrue(stopped);
        Assert.IsNull(test.Movie("film", Home), "The first device is not disturbed again.");
        Assert.AreEqual("news", test.Activity.Streams("tv").Single().Title);
    }

    [TestMethod]
    public void DeadLiveConnection_GivesUpItsPlace_ButAWorkingOneDoesNot()
    {
        var test = new Harness();
        long sent = 100;
        var aborted = 0;
        test.Live("news", Home, abort: () => aborted++)!.TrackProgress(() => sent);

        var before = test.Activity.LiveProgress("tv");
        sent += 188;
        Assert.IsFalse(test.Activity.EndStalled("tv", before));
        Assert.AreEqual(0, aborted);

        Assert.IsTrue(test.Activity.EndStalled("tv", test.Activity.LiveProgress("tv")));
        Assert.AreEqual(1, aborted);
        Assert.IsNotNull(test.Live("news", Home));
    }

    private sealed class Harness
    {
        private readonly ManualTime _time = new();
        public Harness() => Activity = new LoginActivity(_time);
        public LoginActivity Activity { get; }

        public void Advance(double seconds) => _time.Now += TimeSpan.FromSeconds(seconds);

        public LoginStreamLease? Live(string channel, string address, string login = "tv", int limit = 1, Action? abort = null) =>
            Open(channel, address, LoginStreamKind.Live, login, limit, abort);

        public LoginStreamLease? Movie(string title, string address, Action? abort = null) => Open(title, address, LoginStreamKind.OnDemand, "tv", 1, abort);

        public bool Hls(string channel, string address, int limit = 1)
        {
            using var lease = Open(channel, address, LoginStreamKind.Segmented, "tv", limit, null);
            return lease is not null;
        }

        private LoginStreamLease? Open(string title, string address, LoginStreamKind kind, string login, int limit, Action? abort) =>
            Activity.TryOpen(new LoginActivity.OpenRequest(login, limit, new LoginUse(address, "TestPlayer/1.0", "M3U stream"), title, title, kind, abort ?? (() => { })));
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
