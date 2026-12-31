using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using M3Undle.Web.Application;
using M3Undle.Web.Streaming.Configuration;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Observability;
using M3Undle.Web.Streaming.Observability;
using M3Undle.Web.Streaming.Subscribers;
using M3Undle.Web.Streaming.Upstream;
using M3Undle.Web.Streaming.Resolution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace M3Undle.Web.Streaming.Sessions;

public sealed class ChannelSessionManager : IHostedService, IDisposable
{
    private readonly BufferOptions _bufferOptions;
    private readonly SourceFailoverOptions _failoverOptions;
    private readonly StreamProxyOptions _proxyOptions;
    private readonly ReconnectOptions _reconnectOptions;
    private readonly UpstreamStreamConnector _upstreamConnector;
    private readonly UpstreamFailureStrikeStore _strikeStore;
    private readonly StreamAdmissionBackoffStore _admissionBackoffStore;
    private readonly StreamingRegistry _registry;
    private readonly StreamingDiagnosticsStore _diagnosticsStore;
    private readonly IStreamChannelHealthEventRecorder _healthEventRecorder;
    private readonly IStreamChannelHealthProfileService _healthProfileService;
    private readonly IEventService _eventService;
    private readonly M3UndleMetrics? _metrics;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ChannelSessionManager> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly object _admissionGate = new();
    private readonly ConcurrentDictionary<ChannelSessionKey, ChannelStreamSession> _sessions = new();
    private readonly ConcurrentDictionary<ChannelSessionKey, HlsAdmissionSlot> _hlsSlots = new();
    private readonly ConcurrentDictionary<string, RelayAdmissionSlot> _relaySlots = new(StringComparer.Ordinal);
    private readonly Dictionary<ChannelSessionKey, Task> _pendingIdlePreemptions = [];
    // The session each published channel with backups is playing from. Guarded by _admissionGate.
    private readonly Dictionary<string, ChannelStreamSession> _playingSources = new(StringComparer.Ordinal);
    private CancellationTokenSource? _hlsSweepCts;
    private Task? _hlsSweepTask;
    private const int DefaultAdmissionRetryAfterSeconds = 30;
    private static readonly TimeSpan JoinedSessionWaitMargin = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NextSourceRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DefaultHlsSlotTtl = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan DefaultHlsSlotSweepInterval = TimeSpan.FromSeconds(15);

    public ChannelSessionManager(
        IOptions<BufferOptions> bufferOptions,
        IOptions<StreamProxyOptions> proxyOptions,
        IOptions<ReconnectOptions> reconnectOptions,
        UpstreamStreamConnector upstreamConnector,
        UpstreamFailureStrikeStore strikeStore,
        StreamAdmissionBackoffStore admissionBackoffStore,
        StreamingRegistry registry,
        StreamingDiagnosticsStore diagnosticsStore,
        IStreamChannelHealthEventRecorder healthEventRecorder,
        IStreamChannelHealthProfileService healthProfileService,
        IEventService eventService,
        ILoggerFactory loggerFactory,
        TimeProvider timeProvider,
        M3UndleMetrics? metrics = null,
        IOptions<SourceFailoverOptions>? failoverOptions = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _scopeFactory = scopeFactory;
        _failoverOptions = failoverOptions?.Value ?? new SourceFailoverOptions();
        _bufferOptions = bufferOptions.Value;
        _proxyOptions = proxyOptions.Value;
        _reconnectOptions = reconnectOptions.Value;
        _upstreamConnector = upstreamConnector;
        _strikeStore = strikeStore;
        _admissionBackoffStore = admissionBackoffStore;
        _registry = registry;
        _diagnosticsStore = diagnosticsStore;
        _healthEventRecorder = healthEventRecorder;
        _healthProfileService = healthProfileService;
        _eventService = eventService;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ChannelSessionManager>();
        _timeProvider = timeProvider;
        _metrics = metrics;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_admissionGate)
        {
            if (_hlsSweepTask is not null)
                return Task.CompletedTask;

            _hlsSweepCts = new CancellationTokenSource();
            _hlsSweepTask = Task.Run(() => SweepExpiredHlsSlotsLoopAsync(_hlsSweepCts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? sweepCts;
        Task? sweepTask;

        lock (_admissionGate)
        {
            sweepCts = _hlsSweepCts;
            sweepTask = _hlsSweepTask;
            _hlsSweepCts = null;
            _hlsSweepTask = null;
        }

        if (sweepCts is null || sweepTask is null)
            return;

        try
        {
            sweepCts.Cancel();
            await sweepTask.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            sweepCts.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_admissionGate)
        {
            _hlsSweepCts?.Cancel();
            _hlsSweepCts?.Dispose();
            _hlsSweepCts = null;
            _hlsSweepTask = null;
        }
    }

    public ValueTask<ChannelStreamSession> GetOrCreateAsync(StreamSourceDescriptor source, CancellationToken ct)
    {
        return GetOrCreateCoreAsync(source, ct);
    }

    private async ValueTask<ChannelStreamSession> GetOrCreateCoreAsync(StreamSourceDescriptor source, CancellationToken ct)
    {
        var key = source.SessionKey;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Task? preemptionTask = null;

            lock (_admissionGate)
            {
                ThrowIfCoolingDown(key, source.DisplayName, logWarning: true);

                if (_sessions.TryGetValue(key, out var existing))
                {
                    if (!existing.IsAcceptingSubscribers)
                    {
                        _sessions.TryRemove(key, out _);
                    }
                    else
                    {
                        _logger.LogDebug(
                            "Joining existing session {SessionId} for '{DisplayName}' ({SubscriberCount} viewer(s) already watching).",
                            existing.SessionId,
                            source.DisplayName,
                            existing.SubscriberCount);
                        return existing;
                    }
                }

                EvictExpiredHlsSlotsLocked();
                var maxSessions = Math.Max(1, _proxyOptions.MaxConcurrentSessions);
                var activeUpstreams = CountActiveSessionUpstreamsLocked() + CountUniqueHlsUpstreamsLocked() + _relaySlots.Count;
                if (activeUpstreams >= maxSessions)
                {
                    throw CreateAdmissionException(
                        key,
                        source.DisplayName,
                        StreamAdmissionFailureKind.MaxConcurrentSessions,
                        $"Max concurrent sessions ({maxSessions}) reached.",
                        "server is at the maximum of {Limit} concurrent stream(s).",
                        maxSessions);
                }

                var trackedUpstreams = _sessions.Count + CountUniqueHlsUpstreamsLocked() + _relaySlots.Count;
                var shouldPreemptTrackedCapacity = trackedUpstreams >= maxSessions;

                var effectiveProviderCap = source.TunerLimit ?? _proxyOptions.ProviderMaxConcurrentUpstreams;
                if (effectiveProviderCap is { } providerCap and > 0)
                {
                    var providerUpstreams = CountProviderSessionsLocked(key.ProviderId, includeIdleGrace: false)
                        + CountProviderHlsUpstreamsLocked(key.ProviderId)
                        + CountProviderRelaySlotsLocked(key.ProviderId);
                    if (providerUpstreams >= providerCap)
                    {
                        _metrics?.RecordProviderStreamLimitReached(key.ProviderId);
                        throw CreateAdmissionException(
                            key,
                            source.DisplayName,
                            StreamAdmissionFailureKind.ProviderLimit,
                            $"Provider upstream limit ({providerCap}) reached.",
                            "provider has reached its upstream limit of {Limit} stream(s).",
                            providerCap);
                    }

                    var trackedProviderUpstreams = CountProviderSessionsLocked(key.ProviderId, includeIdleGrace: true)
                        + CountProviderHlsUpstreamsLocked(key.ProviderId)
                        + CountProviderRelaySlotsLocked(key.ProviderId);
                    if (trackedProviderUpstreams >= providerCap)
                        preemptionTask = TryBeginProviderIdleCapacityPreemptionLocked(source);
                }

                if (preemptionTask is null && shouldPreemptTrackedCapacity)
                    preemptionTask = TryBeginIdleCapacityPreemptionLocked(source);

                if (preemptionTask is null)
                {
                    // "Uncapped" is worth seeing at admission time, not just inferring from an
                    // absent ProviderLimit rejection later — a provider whose real account has
                    // a concurrent-stream limit but no configured MaxConcurrentStreams gets no
                    // admission protection at all (the provider's own backend silently kills
                    // overflow connections instead), which otherwise only shows up as confusing
                    // downstream recovery failures.
                    _logger.LogInformation(
                        "Opening new stream session for '{DisplayName}' ({ActiveSessions} session(s) now active). ProviderCap={ProviderCap}",
                        source.DisplayName,
                        _sessions.Count + 1,
                        effectiveProviderCap is { } cap ? cap.ToString() : "uncapped");

                    var session = new ChannelStreamSession(
                        source,
                        _bufferOptions,
                        _proxyOptions,
                        _reconnectOptions,
                        _upstreamConnector,
                        _strikeStore,
                        _registry,
                        _diagnosticsStore,
                        _healthEventRecorder,
                        _healthProfileService,
                        _eventService,
                        _loggerFactory.CreateLogger<ChannelStreamSession>(),
                        RemoveIfClosedAsync,
                        _metrics,
                        _failoverOptions);

                    _sessions[key] = session;
                    return session;
                }
            }

            await preemptionTask.WaitAsync(ct);
        }
    }

    // Attaches a viewer to the first source that starts. Without candidates this is the plain
    // single-source path, with its reconnect loop.
    public async Task<SourceAttachment> AttachAsync(
        StreamSourceDescriptor source,
        IReadOnlyList<StreamSourceDescriptor>? candidates,
        HttpContext context,
        CancellationToken ct,
        ViewerPlayback? playback = null)
    {
        if (candidates is null)
        {
            var only = await GetOrCreateAsync(source, ct);
            return new SourceAttachment(only, await only.AttachSubscriberAsync(context, ct), source);
        }

        return await StartFirstSourceAsync(
            candidates,
            async (session, candidate, waitCt) => new SourceAttachment(session, await session.AttachSubscriberAsync(context, waitCt, playback: playback), candidate),
            ct);
    }

    // Plays a channel to one viewer until it ends. When the source fails and the channel has backups, the next one
    // continues the same response. Every source the viewer gets is passed to attached.
    public async Task PlayAsync(
        StreamSourceDescriptor source,
        IReadOnlyList<StreamSourceDescriptor>? candidates,
        HttpContext context,
        Action<SourceAttachment> attached,
        CancellationToken ct)
    {
        var playback = candidates is null ? null : new ViewerPlayback();
        var attachment = await AttachAsync(source, candidates, context, ct, playback);
        while (true)
        {
            attached(attachment);
            await attachment.Subscriber.Completion;

            if (playback is null
                || attachment.Subscriber.DisconnectReason != SubscriberDisconnectReason.SourceLost
                || await ContinueOnNextSourceAsync(candidates!, playback, context, ct) is not { } next)
                return;

            attachment = next;
        }
    }

    private async Task<SourceAttachment?> ContinueOnNextSourceAsync(
        IReadOnlyList<StreamSourceDescriptor> candidates,
        ViewerPlayback playback,
        HttpContext context,
        CancellationToken ct)
    {
        // Without its tables another stream can't be joined to this one. Ending it lets the player tune again.
        if (!playback.Splicer.CanContinue)
            return null;

        playback.Splicer.BeginSplice();
        var lost = _timeProvider.GetTimestamp();
        var isHdhr = StreamLogClassification.ClassifyRoute(context.Request.Path.Value) == StreamLogClassification.HdhrRoute;
        while (true)
        {
            HlsSource? started;
            using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var keepalive = isHdhr ? Task.CompletedTask : SendKeepaliveAsync(context, waiting.Token);
                try
                {
                    started = await StartNextSourceAsync(candidates, lost, ct);
                }
                finally
                {
                    // The next source writes to the same response, so this has to be finished first.
                    await waiting.CancelAsync();
                    await keepalive;
                }
            }

            if (started is null)
                return null;

            using (started)
            {
                try
                {
                    var subscriber = await started.Session.AttachSubscriberAsync(context, ct, playback: playback);
                    _logger.LogInformation(
                        "'{DisplayName}' continues from provider {ProviderId} after {Seconds:F1}s.",
                        started.Source.DisplayName, started.Source.ProviderId, _timeProvider.GetElapsedTime(lost).TotalSeconds);
                    return new SourceAttachment(started.Session, subscriber, started.Source);
                }
                catch (Exception ex) when (CanTryNextSource(ex, ct))
                {
                    // It ended between starting and joining.
                }
            }
        }
    }

    // Finds a source to go on with after one was lost at the given time. When all are down, cooling down or full, it
    // keeps trying until the outage has lasted too long, and then returns null.
    internal async Task<HlsSource?> StartNextSourceAsync(
        IReadOnlyList<StreamSourceDescriptor> candidates, long lost, CancellationToken ct)
    {
        while (_timeProvider.GetElapsedTime(lost) < _reconnectOptions.OutageWindow)
        {
            try
            {
                return await StartForGeneratedHlsAsync(await ReadSourcesAgainAsync(candidates, ct), ct);
            }
            catch (StreamAdmissionException)
            {
                await Task.Delay(NextSourceRetryDelay, _timeProvider, ct);
            }
        }

        _logger.LogWarning("'{DisplayName}' has no source left that plays.", candidates[0].DisplayName);
        return null;
    }

    internal long GetTimestamp() => _timeProvider.GetTimestamp();

    // Empty MPEG-TS packets, so the player doesn't give up on a silent connection.
    private async Task SendKeepaliveAsync(HttpContext context, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                // Never cancelled by ct: the web server closes the connection when a write is cancelled.
                using var stalled = new CancellationTokenSource(_bufferOptions.WriteStallTimeout);
                await context.Response.Body.WriteAsync(ChannelStreamSession.MpegTsNullPacket, stalled.Token);
                await context.Response.Body.FlushAsync(stalled.Token);
                await Task.Delay(ChannelStreamSession.MpegTsKeepaliveInterval, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException)
        {
            // The next source is ready, or the player has left.
        }
    }

    // The channel's sources as they are now: hours may have passed since the viewer tuned in.
    private async Task<IReadOnlyList<StreamSourceDescriptor>> ReadSourcesAgainAsync(
        IReadOnlyList<StreamSourceDescriptor> candidates, CancellationToken ct)
    {
        if (_scopeFactory is null || candidates[0].Entry is null)
            return candidates;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var current = await scope.ServiceProvider.GetRequiredService<StreamRequestResolver>().ReadSourcesAsync(candidates[0], ct);
            if (current.Count > 0)
                return current;

            throw new StreamAdmissionException(
                "No source of this channel is enabled.", StreamAdmissionFailureKind.Cooldown, StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The sources of '{DisplayName}' could not be read again.", candidates[0].DisplayName);
            return candidates;
        }
    }

    // Starts the first source that plays, for generated HLS to read from. Dispose the result once
    // the HLS session holds the stream open itself.
    public Task<HlsSource> StartForGeneratedHlsAsync(IReadOnlyList<StreamSourceDescriptor> candidates, CancellationToken ct)
        => StartFirstSourceAsync(
            candidates,
            async (session, candidate, waitCt) => new HlsSource(session, candidate, await session.StartAndRetainAsync(waitCt)),
            ct);

    private async Task<T> StartFirstSourceAsync<T>(
        IReadOnlyList<StreamSourceDescriptor> candidates,
        Func<ChannelStreamSession, StreamSourceDescriptor, CancellationToken, Task<T>> start,
        CancellationToken ct)
    {
        var started = _timeProvider.GetTimestamp();
        var ordered = PlayingSourceFirst(candidates);
        for (var i = 0; i < ordered.Count; i++)
        {
            var remaining = _failoverOptions.TotalTimeout - _timeProvider.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                break;

            // The last source may use whatever is left of the total.
            var budget = i == ordered.Count - 1 || remaining < _failoverOptions.AttemptTimeout
                ? remaining
                : _failoverOptions.AttemptTimeout;
            var candidate = ordered[i] with { StartupBudget = budget };

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // The attempt ends itself at its budget, releasing the upstream and recording the
            // cooldown. This only stops waiting on a joined session that has no budget.
            waitCts.CancelAfter(remaining + JoinedSessionWaitMargin);
            try
            {
                var session = await GetOrCreateAsync(candidate, ct);
                var result = await start(session, candidate, waitCts.Token);
                RecordPlayingSource(session, candidate, isBackup: candidate.SessionKey != candidates[0].SessionKey);
                return result;
            }
            catch (Exception ex) when (CanTryNextSource(ex, ct))
            {
                RecordSkippedSource(candidate, ex);
            }
        }

        ct.ThrowIfCancellationRequested();

        var retryAfter = candidates
            .Select(x => _strikeStore.IsCoolingDown(x.SessionKey, out var left) ? left : (TimeSpan?)null)
            .Min() ?? TimeSpan.FromSeconds(DefaultAdmissionRetryAfterSeconds);

        throw new StreamAdmissionException(
            "No source for this channel could be started.",
            StreamAdmissionFailureKind.Cooldown,
            StatusCodes.Status503ServiceUnavailable,
            retryAfterSeconds: Math.Max(1, (int)Math.Ceiling(Math.Min(DefaultAdmissionRetryAfterSeconds, retryAfter.TotalSeconds))));
    }

    // Someone already watching this channel decides its source: a new viewer joins them rather than
    // opening a second connection to a source that ranks higher.
    private IReadOnlyList<StreamSourceDescriptor> PlayingSourceFirst(IReadOnlyList<StreamSourceDescriptor> candidates)
    {
        if (candidates[0].PublishedChannelKey is not { } channel)
            return candidates;

        lock (_admissionGate)
        {
            if (!_playingSources.TryGetValue(channel, out var session) || !session.IsAcceptingSubscribers)
                return candidates;

            var playing = candidates.FirstOrDefault(x => x.SessionKey == session.Key);
            return playing is null ? candidates : [playing, .. candidates.Where(x => x != playing)];
        }
    }

    private void RecordPlayingSource(ChannelStreamSession session, StreamSourceDescriptor source, bool isBackup)
    {
        if (source.PublishedChannelKey is not { } channel)
            return;

        lock (_admissionGate)
        {
            // A session that has already closed is not tracked, or it would never be removed.
            if (!_sessions.TryGetValue(session.Key, out var current) || !ReferenceEquals(current, session))
                return;
            if (_playingSources.TryGetValue(channel, out var previous) && ReferenceEquals(previous, session))
                return;

            _playingSources[channel] = session;
        }

        if (!isBackup)
            return;

        _logger.LogInformation(
            "'{DisplayName}' is playing from backup provider {ProviderId}.", source.DisplayName, source.ProviderId);
        RecordSourceDiagnostic(StreamDiagnosticEventKind.BackupSourceSelected, source, "Playing from a backup source.");
    }

    private void RecordSkippedSource(StreamSourceDescriptor source, Exception ex)
    {
        var reason = ex switch
        {
            StreamAdmissionException { FailureKind: StreamAdmissionFailureKind.ProviderLimit } => "its provider is at its stream limit",
            StreamAdmissionException => "it is cooling down after an earlier failure",
            UpstreamConnectException { StatusCode: { } status } connect => $"{connect.FailureKind} (HTTP {status})",
            UpstreamConnectException connect => connect.FailureKind.ToString(),
            _ => "it did not start in time",
        };

        _logger.LogWarning(
            "Skipped a source for '{DisplayName}' ({ProviderId}): {Reason}.", source.DisplayName, source.ProviderId, reason);
        RecordSourceDiagnostic(StreamDiagnosticEventKind.SourceSkipped, source, $"Source skipped: {reason}.", ex as UpstreamConnectException);
    }

    private void RecordSourceDiagnostic(
        StreamDiagnosticEventKind kind, StreamSourceDescriptor source, string message, UpstreamConnectException? failure = null)
        => _diagnosticsStore.Record(new StreamDiagnosticEvent(
            EventId: Guid.NewGuid().ToString("N"),
            TimestampUtc: _timeProvider.GetUtcNow(),
            Kind: kind,
            ProviderId: source.ProviderId,
            ProviderChannelId: source.ProviderChannelId,
            DisplayName: source.DisplayName,
            HttpStatusCode: failure?.StatusCode,
            UpstreamFailureKind: failure?.FailureKind,
            Message: message));

    private static bool CanTryNextSource(Exception ex, CancellationToken ct)
        => !ct.IsCancellationRequested
           && ex switch
           {
               // The server-wide limit applies to every source alike.
               StreamAdmissionException admission => admission.FailureKind != StreamAdmissionFailureKind.MaxConcurrentSessions,
               UpstreamConnectException or TimeoutException or OperationCanceledException => true,
               _ => false,
           };

    public void CheckAdmission(StreamSourceDescriptor source)
    {
        var key = source.SessionKey;

        lock (_admissionGate)
        {
            ThrowIfCoolingDown(key, source.DisplayName, logWarning: false);

            if (_sessions.ContainsKey(key) || _hlsSlots.ContainsKey(key))
                return;

            EvictExpiredHlsSlotsLocked();
            var totalUpstreams = CountActiveSessionUpstreamsLocked() + CountUniqueHlsUpstreamsLocked() + _relaySlots.Count;

            var maxSessions = Math.Max(1, _proxyOptions.MaxConcurrentSessions);
            if (totalUpstreams >= maxSessions)
                throw CreateAdmissionException(
                    key,
                    source.DisplayName,
                    StreamAdmissionFailureKind.MaxConcurrentSessions,
                    $"Max concurrent sessions ({maxSessions}) reached.",
                    "server is at the maximum of {Limit} concurrent stream(s).",
                    maxSessions);

            var effectiveProviderCap = source.TunerLimit ?? _proxyOptions.ProviderMaxConcurrentUpstreams;
            if (effectiveProviderCap is { } providerCap and > 0)
            {
                var providerUpstreams = CountProviderSessionsLocked(key.ProviderId, includeIdleGrace: false)
                    + CountProviderHlsUpstreamsLocked(key.ProviderId)
                    + CountProviderRelaySlotsLocked(key.ProviderId);
                if (providerUpstreams >= providerCap)
                {
                    _metrics?.RecordProviderStreamLimitReached(key.ProviderId);
                    throw CreateAdmissionException(
                        key,
                        source.DisplayName,
                        StreamAdmissionFailureKind.ProviderLimit,
                        $"Provider upstream limit ({providerCap}) reached.",
                        "provider has reached its upstream limit of {Limit} stream(s).",
                        providerCap);
                }
            }
        }
    }

    internal async ValueTask<ChannelStreamSession?> TryGetOrCreateForGeneratedHlsAsync(
        StreamSourceDescriptor source,
        bool useSharedSession,
        CancellationToken ct)
    {
        if (_sessions.TryGetValue(source.SessionKey, out var existing) && existing.IsAcceptingSubscribers)
            return existing;

        if (!useSharedSession)
            return null;

        try
        {
            return await GetOrCreateAsync(source, ct);
        }
        catch (StreamAdmissionException)
        {
            return null;
        }
    }

    public HlsSlotReservation ReserveHlsSlot(StreamSourceDescriptor source, TimeSpan? ttl = null)
    {
        var key = source.SessionKey;
        var effectiveTtl = ttl ?? DefaultHlsSlotTtl;

        lock (_admissionGate)
        {
            ThrowIfCoolingDown(key, source.DisplayName, logWarning: false);

            if (_sessions.ContainsKey(key) || _hlsSlots.ContainsKey(key))
            {
                if (_hlsSlots.TryGetValue(key, out var existingSlot))
                    existingSlot.Touch(effectiveTtl);

                return new HlsSlotReservation(this, key);
            }

            EvictExpiredHlsSlotsLocked();
            var totalUpstreams = CountActiveSessionUpstreamsLocked() + CountUniqueHlsUpstreamsLocked() + _relaySlots.Count;

            var maxSessions = Math.Max(1, _proxyOptions.MaxConcurrentSessions);
            if (totalUpstreams >= maxSessions)
                throw CreateAdmissionException(
                    key,
                    source.DisplayName,
                    StreamAdmissionFailureKind.MaxConcurrentSessions,
                    $"Max concurrent sessions ({maxSessions}) reached.",
                    "server is at the maximum of {Limit} concurrent stream(s).",
                    maxSessions);

            var effectiveProviderCap = source.TunerLimit ?? _proxyOptions.ProviderMaxConcurrentUpstreams;
            if (effectiveProviderCap is { } providerCap and > 0)
            {
                var providerUpstreams = CountProviderSessionsLocked(key.ProviderId, includeIdleGrace: false)
                    + CountProviderHlsUpstreamsLocked(key.ProviderId)
                    + CountProviderRelaySlotsLocked(key.ProviderId);
                if (providerUpstreams >= providerCap)
                    throw CreateAdmissionException(
                        key,
                        source.DisplayName,
                        StreamAdmissionFailureKind.ProviderLimit,
                        $"Provider upstream limit ({providerCap}) reached.",
                        "provider has reached its upstream limit of {Limit} stream(s).",
                        providerCap);
            }

            var newSlot = new HlsAdmissionSlot(
                key,
                source.DisplayName,
                source.RequestedRoute,
                source.RemoteIp,
                source.UserAgent,
                effectiveTtl,
                _timeProvider,
                source.Login);
            _hlsSlots[key] = newSlot;
            _logger.LogInformation(
                "Reserved HLS admission slot for '{DisplayName}' ({TotalUpstreams} upstream(s) now tracked).",
                source.DisplayName,
                totalUpstreams + 1);
            PublishHlsSlotSnapshot(newSlot);

            return new HlsSlotReservation(this, key);
        }
    }

    public void TouchHlsSlot(ChannelSessionKey key, TimeSpan? ttl = null)
    {
        lock (_admissionGate)
        {
            if (_hlsSlots.TryGetValue(key, out var slot))
            {
                slot.Touch(ttl ?? DefaultHlsSlotTtl);
                PublishHlsSlotSnapshot(slot);
            }
        }
    }

    public void ReleaseHlsSlot(ChannelSessionKey key)
    {
        if (_hlsSlots.TryRemove(key, out var slot))
        {
            _registry.RemoveClient(slot.SessionId);
            _registry.RemoveSession(slot.SessionId);
            _logger.LogInformation("Released HLS admission slot for {Key}.", key);
        }
    }

    public void AddHlsSlotBytes(ChannelSessionKey key, long bytes)
    {
        if (bytes > 0 && _hlsSlots.TryGetValue(key, out var slot))
        {
            slot.AddBytes(bytes);
            PublishHlsSlotSnapshot(slot);
        }
    }

    public RelaySlotReservation ReserveRelaySlot(StreamSourceDescriptor source)
    {
        var key = source.SessionKey;

        lock (_admissionGate)
        {
            ThrowIfCoolingDown(key, source.DisplayName, logWarning: false);

            EvictExpiredHlsSlotsLocked();
            var totalUpstreams = CountActiveSessionUpstreamsLocked() + CountUniqueHlsUpstreamsLocked() + _relaySlots.Count;

            var maxSessions = Math.Max(1, _proxyOptions.MaxConcurrentSessions);
            if (totalUpstreams >= maxSessions)
                throw CreateAdmissionException(
                    key,
                    source.DisplayName,
                    StreamAdmissionFailureKind.MaxConcurrentSessions,
                    $"Max concurrent sessions ({maxSessions}) reached.",
                    "server is at the maximum of {Limit} concurrent stream(s).",
                    maxSessions);

            var effectiveProviderCap = source.TunerLimit ?? _proxyOptions.ProviderMaxConcurrentUpstreams;
            if (effectiveProviderCap is { } providerCap and > 0)
            {
                var providerUpstreams = CountProviderSessionsLocked(key.ProviderId, includeIdleGrace: false)
                    + CountProviderHlsUpstreamsLocked(key.ProviderId)
                    + CountProviderRelaySlotsLocked(key.ProviderId);
                if (providerUpstreams >= providerCap)
                {
                    _metrics?.RecordProviderStreamLimitReached(key.ProviderId);
                    throw CreateAdmissionException(
                        key,
                        source.DisplayName,
                        StreamAdmissionFailureKind.ProviderLimit,
                        $"Provider upstream limit ({providerCap}) reached.",
                        "provider has reached its upstream limit of {Limit} stream(s).",
                        providerCap);
                }
            }

            var slot = new RelayAdmissionSlot(
                key,
                source.DisplayName,
                source.RequestedRoute,
                source.RemoteIp,
                source.UserAgent,
                _timeProvider,
                source.Login);
            _relaySlots[slot.SessionId] = slot;
            _logger.LogInformation(
                "Reserved direct-relay slot for '{DisplayName}' ({TotalUpstreams} upstream(s) now tracked).",
                source.DisplayName,
                totalUpstreams + 1);
            PublishRelaySlotSnapshot(slot);

            return new RelaySlotReservation(this, slot.SessionId);
        }
    }

    public void ReportRelaySlotBytes(string slotId, long totalBytes)
    {
        if (_relaySlots.TryGetValue(slotId, out var slot))
        {
            slot.SetTotalBytes(totalBytes);
            PublishRelaySlotSnapshot(slot);
        }
    }

    public void ReleaseRelaySlot(string slotId)
    {
        if (_relaySlots.TryRemove(slotId, out var slot))
        {
            _registry.RemoveClient(slot.SessionId);
            _registry.RemoveSession(slot.SessionId);
            _logger.LogInformation("Released direct-relay slot for {Key}.", slot.Key);
        }
    }

    public bool TryGet(ChannelSessionKey key, out ChannelStreamSession? session)
        => _sessions.TryGetValue(key, out session);

    public IDisposable? RetainGeneratedHlsActivity(ChannelSessionKey key, string? parentStreamSessionId)
    {
        if (string.IsNullOrWhiteSpace(parentStreamSessionId))
            return null;

        if (!_sessions.TryGetValue(key, out var session)
            || !string.Equals(session.SessionId, parentStreamSessionId, StringComparison.Ordinal))
        {
            return null;
        }

        return session.RetainExternalActivity();
    }

    public Task RemoveIfClosedAsync(ChannelSessionKey key, ChannelStreamSession session)
    {
        lock (_admissionGate)
        {
            if (_sessions.TryGetValue(key, out var current) && ReferenceEquals(current, session))
                _sessions.TryRemove(key, out _);

            foreach (var channel in _playingSources.Where(x => ReferenceEquals(x.Value, session)).Select(x => x.Key).ToList())
                _playingSources.Remove(channel);
        }

        return Task.CompletedTask;
    }

    public async Task ResetAllAsync()
    {
        ChannelStreamSession[] sessions;
        HlsAdmissionSlot[] hlsSlots;
        RelayAdmissionSlot[] relaySlots;
        lock (_admissionGate)
        {
            sessions = _sessions.Values.ToArray();
            hlsSlots = _hlsSlots.Values.ToArray();
            relaySlots = _relaySlots.Values.ToArray();
            _sessions.Clear();
            _hlsSlots.Clear();
            _relaySlots.Clear();
            _playingSources.Clear();
        }

        if (sessions.Length > 0)
            _logger.LogInformation("Resetting all {Count} active stream session(s).", sessions.Length);

        foreach (var slot in hlsSlots)
        {
            _registry.RemoveClient(slot.SessionId);
            _registry.RemoveSession(slot.SessionId);
        }

        foreach (var slot in relaySlots)
        {
            _registry.RemoveClient(slot.SessionId);
            _registry.RemoveSession(slot.SessionId);
        }

        foreach (var session in sessions)
            await session.StopAsync();
    }

    internal int SweepExpiredHlsSlots()
    {
        lock (_admissionGate)
        {
            return EvictExpiredHlsSlotsLocked();
        }
    }

    private StreamAdmissionException CreateAdmissionException(
        ChannelSessionKey key,
        string displayName,
        StreamAdmissionFailureKind failureKind,
        string message,
        string warningDetail,
        int limit)
    {
        var observation = _admissionBackoffStore.Observe(
            key,
            failureKind,
            TimeSpan.FromSeconds(DefaultAdmissionRetryAfterSeconds));

        if (observation.IsRepeated)
        {
            _logger.LogDebug(
                "Repeated stream request rejected for '{DisplayName}' — " + warningDetail + " Retry window remains active for {Seconds:F0}s.",
                displayName,
                limit,
                observation.Remaining.TotalSeconds);
        }
        else
        {
            _logger.LogWarning(
                "Stream request rejected for '{DisplayName}' — " + warningDetail,
                displayName,
                limit);
        }

        return new StreamAdmissionException(
            message,
            failureKind,
            StatusCodes.Status503ServiceUnavailable,
            retryAfterSeconds: Math.Max(1, (int)Math.Ceiling(Math.Min(DefaultAdmissionRetryAfterSeconds, observation.Remaining.TotalSeconds))));
    }

    private void ThrowIfCoolingDown(ChannelSessionKey key, string displayName, bool logWarning)
    {
        if (!_strikeStore.IsCoolingDown(key, out var cooldownRemaining))
            return;

        if (logWarning)
        {
            _logger.LogWarning(
                "Stream request rejected for '{DisplayName}' — upstream is in cooldown for {Seconds:F0}s more. Try again shortly.",
                displayName,
                cooldownRemaining.TotalSeconds);
        }

        _diagnosticsStore.Record(new StreamDiagnosticEvent(
            EventId: Guid.NewGuid().ToString("N"),
            TimestampUtc: _timeProvider.GetUtcNow(),
            Kind: StreamDiagnosticEventKind.AdmissionRejected,
            ProviderId: key.ProviderId,
            ProviderChannelId: key.ProviderChannelId,
            DisplayName: displayName,
            CooldownSeconds: cooldownRemaining.TotalSeconds,
            RetryAfterSeconds: Math.Max(1, (int)Math.Ceiling(Math.Min(30, cooldownRemaining.TotalSeconds))),
            Message: "Stream request rejected because upstream source is cooling down."));

        throw new StreamAdmissionException(
            $"Upstream source is cooling down for {cooldownRemaining.TotalSeconds:F0}s.",
            StreamAdmissionFailureKind.Cooldown,
            StatusCodes.Status503ServiceUnavailable,
            retryAfterSeconds: Math.Max(1, (int)Math.Ceiling(Math.Min(30, cooldownRemaining.TotalSeconds))));
    }

    private void PublishHlsSlotSnapshot(HlsAdmissionSlot slot)
    {
        _registry.UpsertSession(new StreamSessionSnapshot(
            SessionId: slot.SessionId,
            ProviderId: slot.Key.ProviderId,
            ProviderChannelId: slot.Key.ProviderChannelId,
            DisplayName: slot.DisplayName,
            State: SessionState.Live,
            SubscriberCount: 1,
            IsShared: false,
            BufferUsedBytes: 0,
            BufferMaxBytes: 0,
            StartedUtc: slot.StartedUtc,
            LastUpstreamByteUtc: slot.LastUpstreamByteUtc,
            ReconnectAttempts: 0,
            LastFailureKind: null,
            TotalBytesRelayed: slot.TotalBytes));

        _registry.UpsertClient(new StreamClientSnapshot(
            ClientId: slot.SessionId,
            SessionId: slot.SessionId,
            RequestedRoute: slot.RequestedRoute,
            RemoteIp: slot.RemoteIp,
            UserAgent: slot.UserAgent,
            ConnectedUtc: slot.StartedUtc,
            BytesSent: slot.TotalBytes,
            QueueDepth: 0,
            Delivery: DeliveryMethod.Hls,
            DeliveryReason: "Native HLS passthrough (upstream serves HLS)",
            DisplayName: slot.DisplayName,
            Login: slot.Login));

        _registry.UpsertProvider(new StreamProviderSnapshot(
            SessionId: slot.SessionId,
            ProviderId: slot.Key.ProviderId,
            ProviderChannelId: slot.Key.ProviderChannelId,
            State: SessionState.Live,
            LastUpstreamByteUtc: slot.LastUpstreamByteUtc,
            ReconnectAttempts: 0,
            LastFailureKind: null,
            ContentType: "application/vnd.apple.mpegurl"));
    }

    private void PublishRelaySlotSnapshot(RelayAdmissionSlot slot)
    {
        _registry.UpsertSession(new StreamSessionSnapshot(
            SessionId: slot.SessionId,
            ProviderId: slot.Key.ProviderId,
            ProviderChannelId: slot.Key.ProviderChannelId,
            DisplayName: slot.DisplayName,
            State: SessionState.Live,
            SubscriberCount: 1,
            IsShared: false,
            BufferUsedBytes: 0,
            BufferMaxBytes: 0,
            StartedUtc: slot.StartedUtc,
            LastUpstreamByteUtc: slot.LastUpstreamByteUtc,
            ReconnectAttempts: 0,
            LastFailureKind: null,
            TotalBytesRelayed: slot.TotalBytes));

        _registry.UpsertClient(new StreamClientSnapshot(
            ClientId: slot.SessionId,
            SessionId: slot.SessionId,
            RequestedRoute: slot.RequestedRoute,
            RemoteIp: slot.RemoteIp,
            UserAgent: slot.UserAgent,
            ConnectedUtc: slot.StartedUtc,
            BytesSent: slot.TotalBytes,
            QueueDepth: 0,
            Delivery: DeliveryMethod.RawTs,
            DeliveryReason: "Direct relay (VOD/series)",
            DisplayName: slot.DisplayName,
            Login: slot.Login));

        _registry.UpsertProvider(new StreamProviderSnapshot(
            SessionId: slot.SessionId,
            ProviderId: slot.Key.ProviderId,
            ProviderChannelId: slot.Key.ProviderChannelId,
            State: SessionState.Live,
            LastUpstreamByteUtc: slot.LastUpstreamByteUtc,
            ReconnectAttempts: 0,
            LastFailureKind: null,
            ContentType: null));
    }

    private int CountActiveSessionUpstreamsLocked()
        => _sessions.Values.Count(s => !s.IsIdleGraceWithNoConsumers);

    private int CountProviderSessionsLocked(string providerId, bool includeIdleGrace)
        => _sessions.Values.Count(s =>
            s.Key.ProviderId == providerId
            && (includeIdleGrace || !s.IsIdleGraceWithNoConsumers));

    private int CountProviderHlsUpstreamsLocked(string providerId)
        => _hlsSlots.Keys.Count(x => x.ProviderId == providerId && !_sessions.ContainsKey(x));

    private int CountProviderRelaySlotsLocked(string providerId)
        => _relaySlots.Values.Count(x => x.Key.ProviderId == providerId);

    private Task? TryBeginIdleCapacityPreemptionLocked(StreamSourceDescriptor source)
    {
        var candidate = _sessions.Values.FirstOrDefault(session =>
            !session.Key.Equals(source.SessionKey)
            && session.IsIdleGraceWithNoConsumers);

        return TryBeginIdlePreemptionLocked(
            candidate,
            source,
            "idle_capacity_preempted",
            IdlePreemptionReason.SessionCapacity);
    }

    private Task? TryBeginProviderIdleCapacityPreemptionLocked(StreamSourceDescriptor source)
    {
        var candidate = _sessions.Values.FirstOrDefault(session =>
            !session.Key.Equals(source.SessionKey)
            && string.Equals(session.Key.ProviderId, source.SessionKey.ProviderId, StringComparison.Ordinal)
            && session.IsIdleGraceWithNoConsumers);

        return TryBeginIdlePreemptionLocked(
            candidate,
            source,
            "provider_idle_capacity_preempted",
            IdlePreemptionReason.ProviderCapacity);
    }

    private Task? TryBeginIdlePreemptionLocked(
        ChannelStreamSession? candidate,
        StreamSourceDescriptor source,
        string stopTrigger,
        IdlePreemptionReason reason)
    {
        if (candidate is null)
            return null;

        if (_pendingIdlePreemptions.TryGetValue(candidate.Key, out var existingTask))
            return existingTask;

        Task preemptionTask = null!;
        preemptionTask = PreemptAsync();
        _pendingIdlePreemptions[candidate.Key] = preemptionTask;
        return preemptionTask;

        async Task PreemptAsync()
        {
            try
            {
                if (reason == IdlePreemptionReason.ProviderCapacity)
                {
                    _logger.LogInformation(
                        "Preempting provider idle-grace session {SessionId} for {ProviderId}/{ProviderChannelId} so '{DisplayName}' can open without exceeding the tracked provider cap.",
                        candidate.SessionId,
                        candidate.Key.ProviderId,
                        candidate.Key.ProviderChannelId,
                        source.DisplayName);
                }
                else
                {
                    _logger.LogInformation(
                        "Preempting idle-grace session {SessionId} for {ProviderId}/{ProviderChannelId} so '{DisplayName}' can open without exceeding the tracked session cap.",
                        candidate.SessionId,
                        candidate.Key.ProviderId,
                        candidate.Key.ProviderChannelId,
                        source.DisplayName);
                }

                await candidate.StopAsync(stopTrigger);
            }
            finally
            {
                lock (_admissionGate)
                {
                    if (_pendingIdlePreemptions.TryGetValue(candidate.Key, out var current)
                        && ReferenceEquals(current, preemptionTask))
                    {
                        _pendingIdlePreemptions.Remove(candidate.Key);
                    }
                }
            }
        }
    }

    private enum IdlePreemptionReason
    {
        SessionCapacity,
        ProviderCapacity,
    }

    private int CountUniqueHlsUpstreamsLocked()
        => _hlsSlots.Keys.Count(k => !_sessions.ContainsKey(k));

    private async Task SweepExpiredHlsSlotsLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(DefaultHlsSlotSweepInterval, _timeProvider);

        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                var evicted = SweepExpiredHlsSlots();
                if (evicted > 0)
                    _logger.LogDebug("Evicted {Count} expired HLS admission slot(s).", evicted);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private int EvictExpiredHlsSlotsLocked()
    {
        var now = _timeProvider.GetUtcNow();
        var expired = _hlsSlots.Where(x => x.Value.ExpiresUtc <= now).Select(x => x.Value).ToArray();
        var removed = 0;
        foreach (var slot in expired)
        {
            if (_hlsSlots.TryRemove(slot.Key, out _))
            {
                _registry.RemoveClient(slot.SessionId);
                _registry.RemoveSession(slot.SessionId);
                removed++;
            }
        }

        return removed;
    }

    internal sealed class HlsAdmissionSlot(
        ChannelSessionKey key,
        string displayName,
        string requestedRoute,
        string? remoteIp,
        string? userAgent,
        TimeSpan ttl,
        TimeProvider timeProvider,
        string? login = null)
    {
        private readonly TimeProvider _timeProvider = timeProvider;
        private long _expiresUnixMs = timeProvider.GetUtcNow().Add(ttl).ToUnixTimeMilliseconds();
        private long _lastUpstreamByteUnixMs;
        private long _totalBytes;

        public string SessionId { get; } = Guid.NewGuid().ToString("N");
        public ChannelSessionKey Key { get; } = key;
        public string? Login { get; } = login;
        public string DisplayName { get; } = displayName;
        public string RequestedRoute { get; } = requestedRoute;
        public string? RemoteIp { get; } = remoteIp;
        public string? UserAgent { get; } = userAgent;
        public DateTimeOffset StartedUtc { get; } = timeProvider.GetUtcNow();

        public DateTimeOffset ExpiresUtc
            => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref _expiresUnixMs));

        public long TotalBytes => Interlocked.Read(ref _totalBytes);

        public DateTimeOffset? LastUpstreamByteUtc
        {
            get
            {
                var ms = Interlocked.Read(ref _lastUpstreamByteUnixMs);
                return ms == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
        }

        public void Touch(TimeSpan newTtl)
        {
            var now = _timeProvider.GetUtcNow();
            Interlocked.Exchange(ref _expiresUnixMs, now.Add(newTtl).ToUnixTimeMilliseconds());
            Interlocked.Exchange(ref _lastUpstreamByteUnixMs, now.ToUnixTimeMilliseconds());
        }

        public void AddBytes(long bytes)
        {
            Interlocked.Add(ref _totalBytes, bytes);
            Interlocked.Exchange(ref _lastUpstreamByteUnixMs, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        }
    }

    internal sealed class RelayAdmissionSlot(
        ChannelSessionKey key,
        string displayName,
        string requestedRoute,
        string? remoteIp,
        string? userAgent,
        TimeProvider timeProvider,
        string? login = null)
    {
        private readonly TimeProvider _timeProvider = timeProvider;
        private long _lastUpstreamByteUnixMs;
        private long _totalBytes;

        public string SessionId { get; } = Guid.NewGuid().ToString("N");
        public ChannelSessionKey Key { get; } = key;
        public string? Login { get; } = login;
        public string DisplayName { get; } = displayName;
        public string RequestedRoute { get; } = requestedRoute;
        public string? RemoteIp { get; } = remoteIp;
        public string? UserAgent { get; } = userAgent;
        public DateTimeOffset StartedUtc { get; } = timeProvider.GetUtcNow();

        public long TotalBytes => Interlocked.Read(ref _totalBytes);

        public DateTimeOffset? LastUpstreamByteUtc
        {
            get
            {
                var ms = Interlocked.Read(ref _lastUpstreamByteUnixMs);
                return ms == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(ms);
            }
        }

        public void SetTotalBytes(long totalBytes)
        {
            Interlocked.Exchange(ref _totalBytes, totalBytes);
            Interlocked.Exchange(ref _lastUpstreamByteUnixMs, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        }
    }

    public sealed class HlsSlotReservation(ChannelSessionManager manager, ChannelSessionKey key) : IDisposable
    {
        private int _disposed;

        public ChannelSessionKey Key { get; } = key;

        public void Touch(TimeSpan? ttl = null) => manager.TouchHlsSlot(Key, ttl);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                manager.ReleaseHlsSlot(Key);
        }
    }

    public sealed class RelaySlotReservation(ChannelSessionManager manager, string slotId) : IDisposable
    {
        private int _disposed;

        public string SlotId { get; } = slotId;

        public void ReportBytes(long totalBytes) => manager.ReportRelaySlotBytes(SlotId, totalBytes);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                manager.ReleaseRelaySlot(SlotId);
        }
    }
}

public sealed record SourceAttachment(
    ChannelStreamSession Session,
    SubscriberConnection Subscriber,
    StreamSourceDescriptor Source);

public sealed record HlsSource(
    ChannelStreamSession Session,
    StreamSourceDescriptor Source,
    IDisposable Retention) : IDisposable
{
    public void Dispose() => Retention.Dispose();
}
