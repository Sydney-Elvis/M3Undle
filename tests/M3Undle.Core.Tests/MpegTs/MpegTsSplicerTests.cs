using M3Undle.Core.MpegTs;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Core.Tests.MpegTs;

[TestClass]
public sealed class MpegTsSplicerTests
{
    private const byte H264 = 0x1b, Hevc = 0x24, Aac = 0x0f, Ac3 = 0x81;
    private const long Wrap = 1L << 33;

    [TestMethod]
    [DataRow(5_000_000L)]
    [DataRow(1_000L)]
    [DataRow(Wrap - 20_000)]
    public void AnotherSource_ContinuesWithTheSameTracksClockAndCounters(long secondClock)
    {
        var splicer = new MpegTsSplicer();
        var first = new FakeTsSource(pmt: 0x1000, video: 0x100, audio: 0x101, clock: 900_000);
        var original = first.Play(frames: 5);
        CollectionAssert.AreEqual(original, splicer.Process(original).ToArray());
        Assert.IsTrue(splicer.CanContinue);

        splicer.BeginSplice();
        var second = new FakeTsSource(pmt: 0x20, video: 0x1e1, audio: 0x1e2, clock: secondClock);
        // It is joined in the middle, so the first pictures can't be decoded.
        var output = splicer.Process(second.Play(frames: 3, cleanPictures: false)).ToArray();
        Assert.IsEmpty(output);
        output = splicer.Process(second.Play(frames: 5)).ToArray();

        var all = Read([.. original, .. output]);
        CollectionAssert.AreEquivalent(new[] { 0, 0x1000, 0x100, 0x101 }, all.Select(x => x.Pid).Distinct().ToArray());
        CollectionAssert.AreEqual(new[] { 0, 0x1000, 0x100 }, Read(output).Take(3).Select(x => x.Pid).ToArray());
        foreach (var track in all.GroupBy(x => x.Pid))
        {
            var counters = track.Select(x => x.Counter).ToArray();
            for (var i = 1; i < counters.Length; i++)
                Assert.AreEqual((counters[i - 1] + 1) & 0x0f, counters[i], $"pid {track.Key:x} packet {i}");
            var times = track.Where(x => x.Time is not null).Select(x => x.Time!.Value).ToArray();
            for (var i = 1; i < times.Length; i++)
                Assert.IsTrue(MpegTsTimestamp.Delta(times[i - 1], times[i]) is > 0 and < 20_000, $"pid {track.Key:x}: {times[i - 1]} to {times[i]}");
        }

        var clocks = all.Where(x => x.Pcr is not null).Select(x => x.Pcr!.Value).ToArray();
        Assert.HasCount(10, clocks);
        for (var i = 1; i < clocks.Length; i++)
            Assert.IsTrue(MpegTsTimestamp.Delta(clocks[i - 1], clocks[i]) is > 0 and < 20_000);
    }

    [TestMethod]
    public void AThirdSource_ContinuesToo()
    {
        var splicer = new MpegTsSplicer();
        splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 900_000).Play(3));
        splicer.BeginSplice();
        var second = Read(splicer.Process(new FakeTsSource(0x20, 0x1e1, 0x1e2, 70_000).Play(3)).ToArray());
        splicer.BeginSplice();
        var third = Read(splicer.Process(new FakeTsSource(0x30, 0x50, 0x51, 12).Play(3)).ToArray());

        var last = second.Last(x => x.Pid == 0x100).Time!.Value;
        Assert.IsTrue(MpegTsTimestamp.Delta(last, third.First(x => x.Pid == 0x100).Time!.Value) is > 0 and < 20_000);
    }

    [TestMethod]
    [DataRow(900_000L)]
    [DataRow(Wrap - 20_000)]
    public void PicturesSentOutOfOrder_AreAllShownAfterTheOldSource(long firstClock)
    {
        var splicer = new MpegTsSplicer();
        // The last picture that arrives is shown three pictures later.
        var original = new FakeTsSource(0x1000, 0x100, 0x101, firstClock) { Reorders = true }.Play(6);
        splicer.Process(original);
        splicer.BeginSplice();
        var output = splicer.Process(new FakeTsSource(0x20, 0x1e1, 0x1e2, 70_000) { Reorders = true }.Play(8)).ToArray();

        var lastShown = Read(original).Last(x => x.Pid == 0x100).Time!.Value;
        var shown = Read(output).Where(x => x.Pid == 0x100).Select(x => MpegTsTimestamp.Delta(lastShown, x.Time!.Value)).ToArray();
        Assert.HasCount(8, shown);
        Assert.AreEqual(3600, shown.Min());
    }

    [TestMethod]
    public void ClockThatRestartedBeforeTheSwitch_IsNotContinuedFromTheOldTime()
    {
        var splicer = new MpegTsSplicer();
        splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 9_000_000).Play(3));
        splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 90_000).Play(3));
        splicer.BeginSplice();
        var output = Read(splicer.Process(new FakeTsSource(0x20, 0x1e1, 0x1e2, 500_000).Play(3)).ToArray());

        Assert.IsTrue(output.First(x => x.Pid == 0x100).Time < 120_000);
    }

    [TestMethod]
    [DataRow(Hevc, Aac)]
    [DataRow(H264, Ac3)]
    public void ASourceWithAnotherCodec_IsRefused(int video, int audio)
    {
        var splicer = new MpegTsSplicer();
        splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 900_000).Play(3));
        splicer.BeginSplice();

        var output = splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 70_000) { VideoType = (byte)video, AudioType = (byte)audio }.Play(3));

        Assert.IsTrue(splicer.Incompatible);
        Assert.IsTrue(output.IsEmpty);
    }

    [TestMethod]
    public void SourceThatNeverMarksACleanPicture_StartsAfterAWhile()
    {
        var splicer = new MpegTsSplicer();
        splicer.Process(new FakeTsSource(0x1000, 0x100, 0x101, 900_000).Play(3));
        splicer.BeginSplice();
        var second = new FakeTsSource(0x1000, 0x100, 0x101, 70_000);

        Assert.IsTrue(splicer.Process(second.Play(70, cleanPictures: false)).IsEmpty);
        Assert.IsFalse(splicer.Process(second.Play(10, cleanPictures: false)).IsEmpty);
    }

    [TestMethod]
    public void DataThatIsNotMpegTs_PassesThrough_AndCannotBeContinued()
    {
        var splicer = new MpegTsSplicer();
        var data = new byte[500];

        Assert.AreEqual(500, splicer.Process(data).Length);
        Assert.IsFalse(splicer.CanContinue);
    }

    private sealed record Packet(int Pid, int Counter, long? Time, long? Pcr);

    private static List<Packet> Read(byte[] data)
    {
        var packets = new List<Packet>();
        for (var i = 0; i < data.Length; i += 188)
        {
            var p = data.AsSpan(i, 188);
            var start = (p[3] & 0x20) != 0 ? 5 + p[4] : 4;
            long? pcr = (p[3] & 0x20) != 0 && (p[5] & 0x10) != 0
                ? ((long)p[6] << 25) | ((long)p[7] << 17) | ((long)p[8] << 9) | ((long)p[9] << 1) | ((long)p[10] >> 7)
                : null;
            var pid = ((p[1] & 0x1f) << 8) | p[2];
            var isPes = (p[1] & 0x40) != 0 && p[start] == 0 && p[start + 1] == 0 && p[start + 2] == 1;
            long? time = isPes
                ? ((long)((p[start + 9] >> 1) & 7) << 30) | ((long)p[start + 10] << 22) | ((long)(p[start + 11] >> 1) << 15) | ((long)p[start + 12] << 7) | ((long)p[start + 13] >> 1)
                : null;
            packets.Add(new Packet(pid, p[3] & 0x0f, time, pcr));
        }

        return packets;
    }
}
