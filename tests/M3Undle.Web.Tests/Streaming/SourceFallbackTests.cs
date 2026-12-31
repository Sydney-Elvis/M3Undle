using M3Undle.Core.Tests.MpegTs;
using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using M3Undle.Web.Streaming.Configuration;
using M3Undle.Web.Streaming.GeneratedHls;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Streaming.Observability;
using M3Undle.Web.Streaming.Resolution;
using M3Undle.Web.Streaming.Sessions;
using M3Undle.Web.Streaming.Subscribers;
using M3Undle.Web.Streaming.Upstream;
using M3Undle.Web.Tests.Stubs;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.IO.Pipelines;
using System.Net;

namespace M3Undle.Web.Tests.Streaming;

[TestClass]
public sealed class SourceFallbackTests
{
    private const string UrlA = "http://a.example.invalid/channel";
    private const string UrlB = "http://b.example.invalid/channel";

    [TestMethod]
    [DataRow(SourceBehaviour.NotFound)]
    [DataRow(SourceBehaviour.Hangs)]
    [DataRow(SourceBehaviour.Refused)]
    [DataRow(SourceBehaviour.EmptyBody)]
    [DataRow(SourceBehaviour.NullPacketsOnly)]
    [DataRow(SourceBehaviour.WebPage)]
    public async Task Tune_PrimaryFailsToStart_BackupPlays(SourceBehaviour primary)
    {
        await using var fixture = await Fixture.CreateAsync(primary, SourceBehaviour.Media);

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-b", attachment.Source.ProviderId);
        await WaitUntilAsync(() => attachment.Subscriber.BytesSent > 0);
        CollectionAssert.AreEqual(new[] { UrlA, UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_HealthyPrimary_OpensOnlyThePrimary()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-a", attachment.Source.ProviderId);
        CollectionAssert.AreEqual(new[] { UrlA }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_PrimaryCoolingDown_SkipsItWithoutConnecting()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Refused, SourceBehaviour.Media);
        var first = await fixture.TuneAsync();

        var second = await fixture.TuneAsync();

        Assert.AreSame(first.Session, second.Session);
        CollectionAssert.AreEqual(new[] { UrlA, UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_BackupAlreadyPlaying_JoinsItEvenAfterThePrimaryRecovers()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Refused, SourceBehaviour.Media);
        var first = await fixture.TuneAsync();
        fixture.Strikes.ClearAll();
        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.Media;

        var second = await fixture.TuneAsync();

        Assert.AreSame(first.Session, second.Session);
        CollectionAssert.AreEqual(new[] { UrlA, UrlB }, fixture.Upstream.Requests);

        // Once everyone has left, the next viewer starts from the top again.
        await first.Session.StopAsync();
        var third = await fixture.TuneAsync();

        Assert.AreEqual("provider-a", third.Source.ProviderId);
    }

    [TestMethod]
    public async Task Tune_BackupInUseByAnotherChannel_StillStartsWithThePrimary()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        var otherChannel = new StreamSourceDescriptor(
            "profile-1", "provider-b", "channel-b", UrlB, "Other", "/live/other", null, null);
        await fixture.Manager.AttachAsync(otherChannel, null, new DefaultHttpContext(), CancellationToken.None);

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-a", attachment.Source.ProviderId);
    }

    [TestMethod]
    public async Task Tune_TwoViewersAtOnceWithPrimaryFailing_ShareOneBackupConnection()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Hangs, SourceBehaviour.Media, backupLimit: 1);
        var firstTune = await fixture.ResolveAsync();
        var secondTune = await fixture.ResolveAsync();

        var attachments = await Task.WhenAll(fixture.AttachAsync(firstTune), fixture.AttachAsync(secondTune));

        Assert.AreSame(attachments[0].Session, attachments[1].Session);
        CollectionAssert.AreEqual(new[] { UrlA, UrlB }, fixture.Upstream.Requests);

        // The backup allows one stream, so another of its channels is refused until this one ends.
        var otherChannel = new StreamSourceDescriptor(
            "profile-1", "provider-b", "another-channel", UrlB, "Other", "/live/other", null, null, TunerLimit: 1);
        var refused = await Assert.ThrowsExactlyAsync<StreamAdmissionException>(
            () => fixture.Manager.AttachAsync(otherChannel, null, new DefaultHttpContext(), CancellationToken.None));
        Assert.AreEqual(StreamAdmissionFailureKind.ProviderLimit, refused.FailureKind);

        await attachments[0].Session.StopAsync();
        using var slot = fixture.Manager.ReserveRelaySlot(otherChannel);
    }

    [TestMethod]
    public async Task Tune_ViewerLeavesWhileThePrimaryHangs_DoesNotOpenTheBackup()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Hangs, SourceBehaviour.Media);
        var resolved = await fixture.ResolveAsync();
        using var viewer = new CancellationTokenSource();

        var tune = fixture.AttachAsync(resolved, viewer.Token);
        await WaitUntilAsync(() => fixture.Upstream.Requests.Count == 1);
        await viewer.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => tune);
        await WaitUntilAsync(() => !fixture.Manager.TryGet(new ChannelSessionKey("provider-a", "channel-a"), out _));
        CollectionAssert.AreEqual(new[] { UrlA }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_FallsBack_RecordsWhyWithoutTheProviderUrl()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.NotFound, SourceBehaviour.Media);

        await fixture.TuneAsync();

        var events = fixture.Diagnostics.Query();
        var skipped = events.Single(x => x.Kind == StreamDiagnosticEventKind.SourceSkipped);
        Assert.AreEqual("provider-a", skipped.ProviderId);
        Assert.AreEqual("Source skipped: UpstreamNotFound (HTTP 404).", skipped.Message);
        Assert.AreEqual("provider-b", events.Single(x => x.Kind == StreamDiagnosticEventKind.BackupSourceSelected).ProviderId);
        Assert.IsFalse(events.Any(x => x.Message?.Contains("example.invalid") == true));
    }

    [TestMethod]
    public async Task GeneratedHls_PrimaryFailsToStart_ReadsFromTheBackupAndJoinsItsViewers()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Hangs, SourceBehaviour.Media);
        var resolved = await fixture.ResolveAsync("/hls/key-live/index.m3u8");
        Assert.IsNotNull(resolved.Candidates);

        using var hls = await fixture.Manager.StartForGeneratedHlsAsync(resolved.Candidates, CancellationToken.None);
        fixture.Strikes.ClearAll();
        using var nextManifestRequest = await fixture.Manager.StartForGeneratedHlsAsync(resolved.Candidates, CancellationToken.None);
        var viewer = await fixture.TuneAsync();

        Assert.AreEqual("provider-b", hls.Source.ProviderId);
        Assert.AreSame(hls.Session, nextManifestRequest.Session);
        Assert.AreSame(hls.Session, viewer.Session);
        CollectionAssert.AreEqual(new[] { UrlA, UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_PrimaryProviderAtCapacity_UsesBackupWithoutHealthPenalty()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media, primaryLimit: 1);
        using var otherStream = fixture.Manager.ReserveRelaySlot(new StreamSourceDescriptor(
            "profile-1", "provider-a", "another-channel", UrlA, "Other", "/live/other", null, null, TunerLimit: 1));

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-b", attachment.Source.ProviderId);
        Assert.IsFalse(fixture.Strikes.IsCoolingDown(new ChannelSessionKey("provider-a", "channel-a"), out _));
        CollectionAssert.AreEqual(new[] { UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Tune_EverySourceFails_Returns503AndLeavesNoSession()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Refused, SourceBehaviour.Hangs);

        var ex = await Assert.ThrowsExactlyAsync<StreamAdmissionException>(() => fixture.TuneAsync());

        Assert.AreEqual(StatusCodes.Status503ServiceUnavailable, ex.StatusCode);
        Assert.IsGreaterThan(0, ex.RetryAfterSeconds.GetValueOrDefault());
        await WaitUntilAsync(() => fixture.Upstream.OpenResponses == 0);
        Assert.IsFalse(fixture.Manager.TryGet(new ChannelSessionKey("provider-a", "channel-a"), out _));
        Assert.IsFalse(fixture.Manager.TryGet(new ChannelSessionKey("provider-b", "channel-b"), out _));
    }

    [TestMethod]
    public async Task Resolve_DisabledPrimaryProvider_OffersOnlyTheBackup()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media, primaryEnabled: false);

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-b", attachment.Source.ProviderId);
        CollectionAssert.AreEqual(new[] { UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Resolve_DeletedPrimaryChannel_PlaysTheRemainingSource()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media, primaryDeleted: true);

        var attachment = await fixture.TuneAsync();

        Assert.AreEqual("provider-b", attachment.Source.ProviderId);
        CollectionAssert.AreEqual(new[] { UrlB }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Resolve_ChannelWithoutBackup_KeepsTheSingleSourcePath()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media, assignBackup: false);

        var resolved = await fixture.ResolveAsync();

        Assert.IsNull(resolved.Candidates);
        Assert.IsNull(resolved.SourceDescriptor!.StartupBudget);
    }

    [TestMethod]
    [DataRow(SourceBehaviour.NotFound)]
    [DataRow(SourceBehaviour.Refused)]
    [DataRow(SourceBehaviour.EmptyBody)]
    [DataRow(SourceBehaviour.Hangs)]
    public async Task Watching_SourceDies_TheBackupContinuesTheSameResponse(SourceBehaviour failure)
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        using var viewer = await fixture.WatchAsync();

        fixture.Upstream.Behaviours[UrlA] = failure;
        await viewer.WaitForSourceAsync("provider-b", moreBytes: 200_000);
        await viewer.LeaveAsync();

        Assert.AreEqual(UrlB, fixture.Upstream.Requests[^1]);
        // The player keeps the tracks it started with, although the backup numbers them differently.
        CollectionAssert.AreEquivalent(new[] { 0, 0x1000, 0x100, 0x101, 0x1fff }, viewer.Pids().Append(0x1fff).Distinct().ToArray());
        Assert.HasCount(2, viewer.Attachments);
        Assert.AreEqual(viewer.Attachments[0].Subscriber.ClientId, viewer.Attachments[1].Subscriber.ClientId);
        Assert.IsTrue(fixture.Strikes.IsCoolingDown(new ChannelSessionKey("provider-a", "channel-a"), out _));
    }

    [TestMethod]
    public async Task Watching_SourceDropsOnceAndComesBack_StaysOnIt()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        using var viewer = await fixture.WatchAsync();

        fixture.Upstream.DropOpenStreams();
        await WaitUntilAsync(() => fixture.Upstream.Requests.Count == 2);
        await viewer.WaitForSourceAsync("provider-a", moreBytes: 100_000);
        await viewer.LeaveAsync();

        CollectionAssert.AreEqual(new[] { UrlA, UrlA }, fixture.Upstream.Requests);
    }

    [TestMethod]
    public async Task Watching_TwoViewersLoseTheSource_ShareOneBackupConnection()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media, backupLimit: 1);
        using var first = await fixture.WatchAsync();
        using var second = await fixture.WatchAsync();

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.NotFound;
        await Task.WhenAll(first.WaitForSourceAsync("provider-b", 50_000), second.WaitForSourceAsync("provider-b", 50_000));

        Assert.AreSame(first.Attachments[^1].Session, second.Attachments[^1].Session);
        Assert.AreEqual(1, fixture.Upstream.Requests.Count(x => x == UrlB));
        Assert.IsFalse(fixture.Manager.TryGet(new ChannelSessionKey("provider-a", "channel-a"), out _));

        // The first source is well again: whoever is watching stays where they are.
        fixture.Strikes.ClearAll();
        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.Media;
        await first.WaitForSourceAsync("provider-b", 50_000);
        Assert.HasCount(2, first.Attachments);
    }

    [TestMethod]
    public async Task Watching_ViewerOfTheSameSourceWithoutBackups_StaysAndWaits()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        using var viewer = await fixture.WatchAsync();
        var plain = new StreamSourceDescriptor("profile-2", "provider-a", "channel-a", UrlA, "Test Channel", "/live/x", null, null);
        using var other = await fixture.WatchAsync(plain, null);

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.Refused;
        await viewer.WaitForSourceAsync("provider-b", 50_000);
        Assert.IsFalse(other.Playing.IsCompleted);

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.Media;
        await other.WaitForSourceAsync("provider-a", 100_000);
        Assert.HasCount(1, other.Attachments);
    }

    [TestMethod]
    public async Task Watching_EverySourceDown_KeepsTheConnectionAliveUntilOneReturns()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Refused);
        using var viewer = await fixture.WatchAsync();

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.NotFound;
        await WaitUntilAsync(() => fixture.Upstream.Requests.Contains(UrlB));
        var received = viewer.Received.Length;
        await WaitUntilAsync(() => viewer.Received.Length >= received + 188);
        Assert.IsFalse(viewer.Playing.IsCompleted);

        fixture.Strikes.ClearAll();
        fixture.Upstream.Behaviours[UrlB] = SourceBehaviour.Media;
        await viewer.WaitForSourceAsync("provider-b", 50_000);
    }

    [TestMethod]
    public async Task Watching_BackupUsesAnotherCodec_EndsSoThePlayerTunesAgain()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.OtherCodec);
        using var viewer = await fixture.WatchAsync();

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.NotFound;
        await viewer.Playing.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(SubscriberDisconnectReason.IncompatibleBackup, viewer.Attachments[^1].Subscriber.DisconnectReason);
        Assert.AreEqual("provider-b", (await fixture.TuneAsync()).Source.ProviderId);
    }

    [TestMethod]
    public async Task Watching_BackupAddedSinceTuning_IsUsed()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        using var viewer = await fixture.WatchAsync();
        const string UrlC = "http://c.example.invalid/channel";
        fixture.Upstream.Behaviours[UrlC] = SourceBehaviour.Media;
        await fixture.ReplaceBackupUrlAsync(UrlC);

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.NotFound;
        await viewer.WaitForSourceAsync("provider-b", 50_000);

        Assert.AreEqual(UrlC, fixture.Upstream.Requests[^1]);
    }

    [TestMethod]
    public async Task GeneratedHls_SourceLost_TheNextOneContinuesTheSamePlaylist()
    {
        await using var fixture = await Fixture.CreateAsync(SourceBehaviour.Media, SourceBehaviour.Media);
        await using var ffmpeg = GeneratedHlsSessionManagerTests.FakeFfmpegBinary.Create(writeManifest: true);
        await using var hls = GeneratedHlsSessionManagerTests.CreateManager(
            ffmpeg.Root, ffmpeg.ExePath, startupTimeoutSeconds: 15, channelSessionManager: fixture.Manager);
        await hls.StartAsync(CancellationToken.None);
        var candidates = (await fixture.ResolveAsync("/hls/key-live/index.m3u8")).Candidates!;
        string ArgumentsOf(string providerId) => Path.Combine(ffmpeg.Root, $"{providerId.ToLowerInvariant()}.txt");
        string RelayUrl(ChannelSessionKey key)
            => $"http://relay.test/x.ts?argsOut={Uri.EscapeDataString(ArgumentsOf(key.ProviderId))}" + (key == candidates[0].SessionKey ? "&exitAfterMs=1500" : "");
        var request = new GeneratedHlsSessionRequest(
            RelayUrl(candidates[0].SessionKey), "Test Channel", AdmissionKey: candidates[0].SessionKey, InternalRelaySecret: "secret",
            ParentStreamSessionId: "first", Candidates: candidates, RelayUrl: RelayUrl);

        fixture.Upstream.Behaviours[UrlA] = SourceBehaviour.NotFound;
        var first = await hls.CreateSessionAsync(request, CancellationToken.None);
        Assert.IsNotNull(first);
        await WaitUntilAsync(() => ReadWhenWritten(ArgumentsOf("provider-b")).Contains("index.m3u8") && fixture.Manager.TryGet(candidates[1].SessionKey, out _));
        var joined = await hls.CreateSessionAsync(request, CancellationToken.None);

        Assert.AreEqual(first.SessionId, joined!.SessionId);
        Assert.IsNotNull(await hls.ReadManifestAsync(first.SessionId, CancellationToken.None));
        Assert.DoesNotContain("append_list", ReadWhenWritten(ArgumentsOf("provider-a")));
        Assert.Contains("+append_list+discont_start", ReadWhenWritten(ArgumentsOf("provider-b")));

        // Nothing is started again once the session has been stopped.
        await hls.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => !fixture.Manager.TryGet(candidates[1].SessionKey, out _));
        Assert.AreEqual(0, hls.ActiveSessionCount);
    }

    // Another process writes it.
    private static string ReadWhenWritten(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    public enum SourceBehaviour
    {
        Media,
        NotFound,
        Hangs,
        Refused,
        EmptyBody,
        NullPacketsOnly,
        WebPage,
        OtherCodec,
    }

    /// <summary>Someone watching the channel, and everything their player received.</summary>
    private sealed class Viewer : System.IO.Stream
    {
        private readonly CancellationTokenSource _leave = new();
        private readonly MemoryStream _received = new();

        public List<SourceAttachment> Attachments { get; } = [];

        public Task Playing { get; private set; } = Task.CompletedTask;

        public byte[] Received
        {
            get { lock (_received) return _received.ToArray(); }
        }

        public static async Task<Viewer> StartAsync(ChannelSessionManager manager, StreamSourceDescriptor source, IReadOnlyList<StreamSourceDescriptor>? candidates)
        {
            var viewer = new Viewer();
            var context = new DefaultHttpContext { RequestAborted = viewer._leave.Token };
            context.Request.Path = "/live/key-live";
            context.Response.Body = viewer;
            viewer.Playing = manager.PlayAsync(source, candidates, context, viewer.Attachments.Add, viewer._leave.Token);
            await viewer.WaitForSourceAsync("provider-a", moreBytes: 20_000);
            return viewer;
        }

        public async Task WaitForSourceAsync(string providerId, int moreBytes)
        {
            await WaitUntilAsync(() => Playing.IsFaulted || Attachments.LastOrDefault()?.Source.ProviderId == providerId);
            if (Playing.IsFaulted)
                await Playing;
            var target = Received.Length + moreBytes;
            await WaitUntilAsync(() => Received.Length >= target);
        }

        public async Task LeaveAsync()
        {
            await _leave.CancelAsync();
            await Playing;
        }

        public IEnumerable<int> Pids() => Received.Chunk(188).Select(x => ((x[1] & 0x1f) << 8) | x[2]);

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_received)
                _received.Write(buffer, offset, count);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            lock (_received)
                _received.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;

        public override void Flush() { }

        protected override void Dispose(bool disposing) => _leave.Cancel();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class FakeUpstream(Dictionary<string, SourceBehaviour> behaviours) : HttpMessageHandler, IHttpClientFactory
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, SourceBehaviour> Behaviours { get; } = new(behaviours);

        private readonly List<string> _requests = [];
        private int _openResponses;
        private int _drops;

        public void DropOpenStreams() => Interlocked.Increment(ref _drops);

        public List<string> Requests
        {
            get { lock (_requests) return [.. _requests]; }
        }

        public int OpenResponses => Volatile.Read(ref _openResponses);

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (_requests)
                _requests.Add(url);

            switch (Behaviours[url])
            {
                case SourceBehaviour.NotFound:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case SourceBehaviour.Refused:
                    throw new HttpRequestException("Connection refused.");
                case SourceBehaviour.Hangs:
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException("Unreachable.");
                case SourceBehaviour.EmptyBody:
                    return Ok(new ByteArrayContent([]));
                case SourceBehaviour.WebPage:
                    return Ok(new StringContent("<html><body>Account expired</body></html>"));
                case SourceBehaviour.NullPacketsOnly:
                    return Ok(new ByteArrayContent(Packets(pid: 0x1FFF, count: 10)));
                default:
                    var pipe = new Pipe();
                    Interlocked.Increment(ref _openResponses);
                    _ = Task.Run(async () =>
                    {
                        // Every provider numbers its tracks and sets its clock in its own way.
                        var source = url == UrlA
                            ? new FakeTsSource(pmt: 0x1000, video: 0x100, audio: 0x101, clock: 900_000)
                            : new FakeTsSource(pmt: 0x20, video: 0x1e1, audio: 0x1e2, clock: 77) { VideoType = (byte)(Behaviours[url] == SourceBehaviour.OtherCodec ? 0x24 : 0x1b) };
                        var drops = Volatile.Read(ref _drops);
                        var behaviour = Behaviours[url];
                        try
                        {
                            while (drops == Volatile.Read(ref _drops)
                                   && (Behaviours[url] == behaviour || Behaviours[url] == SourceBehaviour.Hangs)
                                   && (Behaviours[url] == SourceBehaviour.Hangs || !(await pipe.Writer.WriteAsync(source.Play(frames: 5))).IsCompleted))
                                await Task.Delay(5);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _openResponses);
                            await pipe.Writer.CompleteAsync();
                        }
                    });
                    return Ok(new StreamContent(pipe.Reader.AsStream()));
            }
        }

        private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

        private static byte[] Packets(int pid, int count)
        {
            var data = new byte[188 * count];
            for (var start = 0; start < data.Length; start += 188)
            {
                data[start] = 0x47;
                data[start + 1] = (byte)(pid >> 8);
                data[start + 2] = (byte)pid;
                data[start + 3] = 0x10;
            }

            return data;
        }
    }

    private sealed class Fixture(
        ServiceProvider services,
        ApplicationDbContext db,
        string directory) : IAsyncDisposable
    {
        public required FakeUpstream Upstream { get; init; }

        public required ChannelSessionManager Manager { get; init; }

        public required UpstreamFailureStrikeStore Strikes { get; init; }

        public required StreamingDiagnosticsStore Diagnostics { get; init; }

        public async Task<StreamResolveResult> ResolveAsync(string path = "/live/key-live")
        {
            var context = new DefaultHttpContext();
            context.Request.Path = path;
            context.SetResolvedClientAccess(new ResolvedClientAccess(
                new AccessCredential("cred-1", "user", "hash", true, AccessCredentialAuthType.UsernamePassword),
                new AccessBinding("cred-1", "profile-1", ["profile-1"], "hdhr-main"),
                ClientCredentialTransport.None,
                null));

            return await new StreamRequestResolver(db, NullLogger<StreamRequestResolver>.Instance)
                .ResolveAsync("key-live", context, CancellationToken.None);
        }

        public async Task<SourceAttachment> TuneAsync()
        {
            var resolved = await ResolveAsync();
            Assert.IsTrue(resolved.IsSuccess, resolved.FailureMessage);
            return await AttachAsync(resolved);
        }

        public Task<SourceAttachment> AttachAsync(StreamResolveResult resolved, CancellationToken ct = default)
            => Manager.AttachAsync(resolved.SourceDescriptor!, resolved.Candidates, new DefaultHttpContext(), ct);

        public async Task<Viewer> WatchAsync()
        {
            var resolved = await ResolveAsync();
            return await WatchAsync(resolved.SourceDescriptor!, resolved.Candidates);
        }

        public Task<Viewer> WatchAsync(StreamSourceDescriptor source, IReadOnlyList<StreamSourceDescriptor>? candidates)
            => Viewer.StartAsync(Manager, source, candidates);

        public Task ReplaceBackupUrlAsync(string url)
            => db.ProviderChannels.Where(x => x.ProviderChannelId == "channel-b").ExecuteUpdateAsync(x => x.SetProperty(y => y.StreamUrl, url));

        public static async Task<Fixture> CreateAsync(
            SourceBehaviour primary,
            SourceBehaviour backup,
            bool assignBackup = true,
            bool primaryEnabled = true,
            int? primaryLimit = null,
            bool primaryDeleted = false,
            int? backupLimit = null)
        {
            var directory = Path.Combine(Path.GetTempPath(), "m3undle-source-fallback-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);

            // A connection can't be used by two viewers at once, so everyone opens their own.
            var database = $"Data Source={Path.Combine(directory, "test.db")};Pooling=False";
            var services = new ServiceCollection()
                .AddDbContext<ApplicationDbContext>(o => o.UseSqlite(database))
                .AddLogging()
                .AddScoped<StreamRequestResolver>()
                .BuildServiceProvider();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(database).Options);
            await db.Database.EnsureCreatedAsync();
            var now = DateTime.UtcNow;

            db.Profiles.Add(new Profile
            {
                ProfileId = "profile-1", Name = "Profile", Enabled = true, OutputName = "Profile",
                MergeMode = "default", CreatedUtc = now, UpdatedUtc = now,
            });

            foreach (var (id, url, enabled, limit, priority) in new[]
                     {
                         ("a", UrlA, primaryEnabled, primaryLimit, 1),
                         ("b", UrlB, true, backupLimit, 2),
                     })
            {
                db.Providers.Add(new Provider
                {
                    ProviderId = $"provider-{id}", Name = $"Provider {id}", Enabled = enabled,
                    PlaylistUrl = $"http://{id}.example.invalid/list.m3u", TimeoutSeconds = 30,
                    MaxConcurrentStreams = limit, CleanRelayMode = "off", CreatedUtc = now, UpdatedUtc = now,
                });
                db.ProfileProviders.Add(new ProfileProvider
                {
                    ProfileId = "profile-1", ProviderId = $"provider-{id}", Priority = priority, Enabled = true,
                });
                db.FetchRuns.Add(new FetchRun
                {
                    FetchRunId = $"run-{id}", ProviderId = $"provider-{id}", StartedUtc = now, Status = "ok", Type = "snapshot",
                });
                db.ProviderChannels.Add(new ProviderChannel
                {
                    ProviderChannelId = $"channel-{id}", ProviderId = $"provider-{id}", DisplayName = "Test Channel",
                    StreamUrl = url, FirstSeenUtc = now, LastSeenUtc = now, Active = true, ContentType = "live",
                    LastFetchRunId = $"run-{id}",
                });
            }

            if (assignBackup)
            {
                db.CanonicalChannels.Add(new CanonicalChannel
                {
                    ChannelId = "canonical-1", ProfileId = "profile-1", DisplayName = "Test Channel", ChannelNumber = 1,
                    Enabled = true, EventPolicy = "none", CreatedUtc = now, UpdatedUtc = now,
                });
                foreach (var (id, priority) in new[] { ("a", 1), ("b", 2) })
                {
                    db.ChannelSources.Add(new ChannelSource
                    {
                        ChannelSourceId = $"source-{id}", ChannelId = "canonical-1", ProviderId = $"provider-{id}",
                        ProviderChannelId = $"channel-{id}", Priority = priority, Enabled = true,
                        HealthState = "unknown", CreatedUtc = now, UpdatedUtc = now,
                    });
                }
            }

            var indexPath = Path.Combine(directory, "channel_index.ndjson");
            await ChannelIndexStore.WriteAsync(
                indexPath,
                ChannelIndexStore.GetIdxPath(indexPath),
                [new ChannelIndexEntry("key-live", "Test Channel", null, null, null, "News", 1, "channel-a", UrlA, "provider-a", assignBackup ? "canonical-1" : null)],
                CancellationToken.None);
            db.Snapshots.Add(new Snapshot
            {
                SnapshotId = Guid.NewGuid().ToString("N"), ProfileId = "profile-1", CreatedUtc = now, Status = "active",
                PlaylistPath = indexPath, XmltvPath = indexPath, ChannelIndexPath = indexPath, StatusJsonPath = indexPath,
                ChannelCountPublished = 1, LiveChannelCount = 1,
            });
            await db.SaveChangesAsync();

            if (primaryDeleted)
            {
                await db.ChannelSources.Where(x => x.ProviderChannelId == "channel-a").ExecuteDeleteAsync();
                await db.ProviderChannels.Where(x => x.ProviderChannelId == "channel-a").ExecuteDeleteAsync();
            }

            var upstream = new FakeUpstream(new() { [UrlA] = primary, [UrlB] = backup });
            var reconnect = Options.Create(new ReconnectOptions { ContentStallTimeout = TimeSpan.FromSeconds(2) });
            var health = new StreamChannelHealthProfileService(
                services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<StreamChannelHealthProfileService>.Instance);
            var strikes = new UpstreamFailureStrikeStore();
            var connector = new UpstreamStreamConnector(
                upstream,
                services.GetRequiredService<IServiceScopeFactory>(),
                health,
                reconnect,
                Options.Create(new GeneratedHlsOptions { FfmpegPath = string.Empty }),
                Options.Create(new CleanRelayOptions()),
                NullLogger<UpstreamStreamConnector>.Instance);
            var diagnostics = new StreamingDiagnosticsStore(Options.Create(new StreamProxyOptions()));
            var manager = new ChannelSessionManager(
                Options.Create(new BufferOptions()),
                Options.Create(new StreamProxyOptions { StreamingEnabled = true, IdleGrace = TimeSpan.FromSeconds(5) }),
                reconnect,
                connector,
                strikes,
                new StreamAdmissionBackoffStore(),
                new StreamingRegistry(Options.Create(new StreamProxyOptions())),
                diagnostics,
                NoopStreamChannelHealthEventRecorder.Instance,
                health,
                new NullEventService(),
                NullLoggerFactory.Instance,
                TimeProvider.System,
                failoverOptions: Options.Create(new SourceFailoverOptions
                {
                    AttemptTimeout = TimeSpan.FromMilliseconds(500),
                    TotalTimeout = TimeSpan.FromSeconds(3),
                    SwitchAfter = TimeSpan.FromSeconds(1),
                }),
                scopeFactory: services.GetRequiredService<IServiceScopeFactory>());

            return new Fixture(services, db, directory) { Upstream = upstream, Manager = manager, Strikes = strikes, Diagnostics = diagnostics };
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.ResetAllAsync();
            await db.DisposeAsync();
            await services.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}
