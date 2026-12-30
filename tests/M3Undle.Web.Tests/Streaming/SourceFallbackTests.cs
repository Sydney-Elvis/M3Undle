using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using M3Undle.Web.Streaming.Configuration;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Streaming.Observability;
using M3Undle.Web.Streaming.Resolution;
using M3Undle.Web.Streaming.Sessions;
using M3Undle.Web.Streaming.Upstream;
using M3Undle.Web.Tests.Stubs;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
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

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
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
    }

    private sealed class FakeUpstream(Dictionary<string, SourceBehaviour> behaviours) : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, SourceBehaviour> Behaviours { get; } = behaviours;

        private readonly List<string> _requests = [];
        private int _openResponses;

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
                        var data = Packets(pid: 0x100, count: 10);
                        try
                        {
                            while (!(await pipe.Writer.WriteAsync(data)).IsCompleted)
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
        SqliteConnection connection,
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

            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection()
                .AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection))
                .BuildServiceProvider();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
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
            var reconnect = Options.Create(new ReconnectOptions());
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
                }));

            return new Fixture(connection, services, db, directory) { Upstream = upstream, Manager = manager, Strikes = strikes, Diagnostics = diagnostics };
        }

        public async ValueTask DisposeAsync()
        {
            await Manager.ResetAllAsync();
            await db.DisposeAsync();
            await services.DisposeAsync();
            await connection.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}
