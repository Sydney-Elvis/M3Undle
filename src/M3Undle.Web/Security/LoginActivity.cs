using M3Undle.Web.Streaming.Observability;

namespace M3Undle.Web.Security;

/// <summary>The login a request was made with, for showing it next to a stream.</summary>
public sealed record LoginRef(string Id, string Name);

/// <summary>Where a login was used from. <paramref name="Endpoint"/> names what was asked for and never holds a password.</summary>
public sealed record LoginUse(string? Address, string? UserAgent, string Endpoint)
{
    public const string HdHomeRun = "HDHomeRun";
    private const int MaxUserAgentLength = 200;

    public static LoginUse From(HttpContext context)
    {
        // Some players use another name for their video requests, so the redirect to HLS passes the app's own one along.
        var userAgent = context.Request.Query["_ua"].ToString();
        if (string.IsNullOrWhiteSpace(userAgent))
            userAgent = context.Request.Headers.UserAgent.ToString();
        userAgent = new string(userAgent.Where(c => !char.IsControl(c)).Take(MaxUserAgentLength).ToArray()).Trim();
        return new LoginUse(
            RemoteIpAddressFormatter.Format(context.Connection.RemoteIpAddress),
            userAgent.Length == 0 ? null : userAgent,
            Describe(context));
    }

    private static string Describe(HttpContext context)
    {
        if (context.Request.RouteValues.ContainsKey("xtreamUser"))
            return "Xtream stream";

        var path = context.Request.Path;
        if (path.StartsWithSegments("/player_api.php")) return "Xtream";
        if (path.StartsWithSegments("/get.php")) return "Xtream playlist";
        if (path.StartsWithSegments("/xmltv.php")) return "Xtream guide";
        if (path.StartsWithSegments("/m3u")) return "M3U playlist";
        if (path.StartsWithSegments("/xmltv")) return "XMLTV guide";
        var value = path.Value ?? string.Empty;
        return new[] { "/hdhr", "/tuner", "/auto/", "/discover", "/lineup", "/device.xml" }.Any(x => value.StartsWith(x, StringComparison.OrdinalIgnoreCase))
            ? HdHomeRun
            : "M3U stream";
    }
}

public enum LoginStreamKind
{
    /// <summary>One connection for as long as the viewer watches. Every connection is a stream.</summary>
    Live,

    /// <summary>A movie or episode. Players open several connections for one title, and none while paused.</summary>
    OnDemand,

    /// <summary>HLS: many short requests and no connection to tell when the viewer stops.</summary>
    Segmented,
}

public sealed record LoginStream(string Title, string? Address, string? UserAgent, DateTimeOffset StartedUtc);

public sealed record LoginRefusal(string Title, string? Address, string? UserAgent, DateTimeOffset AtUtc);

/// <summary>
/// What each login is playing right now, and its stream limit. A device over the limit is refused; the ones already
/// playing go on. Movies and HLS are told apart by address and title, because players make many requests for one title
/// and may name themselves differently on each: two devices at one address with the same title count as one stream.
/// </summary>
public sealed class LoginActivity(TimeProvider time)
{
    /// <summary>A movie or HLS stream without requests for this long has stopped.</summary>
    internal static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(15);

    /// <summary>How long a new stream waits for another to end before it is refused, as when a player changes channels.</summary>
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    /// <summary>The last requests of the previous channel may still arrive this long after a channel change.</summary>
    internal static readonly TimeSpan ChangeoverGrace = TimeSpan.FromSeconds(3);

    /// <summary>This many returns to a replaced title, each within <see cref="ReturnWindow"/>, are two devices and not one viewer.</summary>
    internal const int MaxReturns = 4;
    internal static readonly TimeSpan ReturnWindow = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ContestedFor = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HlsTitleLifetime = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LoginState> _logins = new(StringComparer.Ordinal);
    private readonly Dictionary<(string LoginId, string SessionId), (string Key, string Title, DateTimeOffset At)> _hlsTitles = [];

    public void RecordUse(string loginId, LoginUse use)
    {
        lock (_gate)
            State(loginId).LastUse = (use, time.GetUtcNow());
    }

    public (LoginUse Use, DateTimeOffset AtUtc)? LastUse(string loginId)
    {
        lock (_gate)
            return _logins.TryGetValue(loginId, out var state) ? state.LastUse : null;
    }

    public LoginRefusal? LastRefusal(string loginId)
    {
        lock (_gate)
            return _logins.TryGetValue(loginId, out var state) ? state.LastRefusal : null;
    }

    public IReadOnlyList<LoginStream> Streams(string loginId)
    {
        lock (_gate)
        {
            if (!_logins.TryGetValue(loginId, out var state))
                return [];
            state.Prune(time.GetUtcNow());
            return state.Slots.OrderBy(x => x.StartedUtc).Select(x => new LoginStream(x.Title, x.Address, x.UserAgent, x.StartedUtc)).ToList();
        }
    }

    /// <summary>
    /// Counts a stream for the request's login until the lease is disposed. Null when the login is at its limit.
    /// A request without a login, because none is required, is never counted.
    /// </summary>
    public async Task<LoginStreamLease?> OpenAsync(HttpContext context, string streamKey, string title, LoginStreamKind kind, CancellationToken ct)
    {
        if (context.GetLogin() is not { } login)
            return LoginStreamLease.Uncounted;

        var request = new OpenRequest(login.Id, context.GetResolvedClientAccess().Credential.MaxStreams, LoginUse.From(context), streamKey, title, kind, context.Abort);
        if (TryOpen(request) is { } lease)
            return lease;

        var progress = LiveProgress(login.Id);
        var deadline = time.GetUtcNow() + MaxWait;
        while (time.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, time, ct);
            if (TryOpen(request) is { } freed)
                return freed;
        }

        // A device that lost its network leaves a connection behind that takes a minute or more to fail.
        if (EndStalled(login.Id, progress) && TryOpen(request) is { } replaced)
            return replaced;

        Refuse(request);
        return null;
    }

    /// <summary>Remembers which channel a generated HLS session plays, because its segment requests don't say.</summary>
    public void BindHls(HttpContext context, string sessionId, string streamKey, string title)
    {
        if (context.GetLogin() is not { } login)
            return;

        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_hlsTitles.Count > 500)
            {
                foreach (var old in _hlsTitles.Where(x => now - x.Value.At > HlsTitleLifetime).Select(x => x.Key).ToList())
                    _hlsTitles.Remove(old);
            }

            _hlsTitles[(login.Id, sessionId)] = (streamKey, title, now);
        }
    }

    /// <summary>Keeps an HLS stream counted for another request. False when the login is at its limit without it.</summary>
    public bool ContinueHls(HttpContext context, string sessionId)
    {
        if (context.GetLogin() is not { } login)
            return true;

        (string Key, string Title, DateTimeOffset At) known;
        lock (_gate)
        {
            known = _hlsTitles.TryGetValue((login.Id, sessionId), out var bound) ? bound : (sessionId, "HLS stream", default);
            _hlsTitles[(login.Id, sessionId)] = known with { At = time.GetUtcNow() };
        }

        return Continue(context, login, known.Key, known.Title);
    }

    /// <summary>Like <see cref="ContinueHls"/>, for a provider's own HLS that is passed through under the channel's key.</summary>
    public bool ContinueStream(HttpContext context, string streamKey, string title)
        => context.GetLogin() is not { } login || Continue(context, login, streamKey, title);

    private bool Continue(HttpContext context, LoginRef login, string streamKey, string title)
    {
        var request = new OpenRequest(
            login.Id, context.GetResolvedClientAccess().Credential.MaxStreams, LoginUse.From(context), streamKey, title, LoginStreamKind.Segmented, Abort: null);
        if (TryOpen(request) is not null)
            return true;
        Refuse(request);
        return false;
    }

    internal sealed record OpenRequest(string LoginId, int Limit, LoginUse From, string StreamKey, string Title, LoginStreamKind Kind, Action? Abort);

    internal LoginStreamLease? TryOpen(OpenRequest request)
    {
        List<Action> aborts = [];
        LoginStreamLease? lease;
        lock (_gate)
            lease = TryOpenLocked(request, aborts);
        foreach (var abort in aborts)
            abort();
        return lease;
    }

    private LoginStreamLease? TryOpenLocked(OpenRequest request, List<Action> aborts)
    {
        var now = time.GetUtcNow();
        var state = State(request.LoginId);
        state.Prune(now);
        var key = (request.From.Address, request.StreamKey);

        if (request.Kind != LoginStreamKind.Live && state.Slots.FirstOrDefault(x => x.Kind != LoginStreamKind.Live && x.Key == key) is { } current)
            return Join(current, request, now);

        var replaced = request.Kind == LoginStreamKind.Live ? null : state.Replaced.GetValueOrDefault(key);
        var returning = replaced is not null && now - replaced.AtUtc < ReturnWindow;
        if (returning && request.Kind == LoginStreamKind.Segmented && now - replaced!.AtUtc < ChangeoverGrace)
            return LoginStreamLease.Uncounted;

        Slot? previous = null;
        if (request.Limit > 0 && state.Slots.Count >= request.Limit)
        {
            // Over the limit by more than one after it was lowered: nothing new until enough has ended.
            if (state.Slots.Count > request.Limit)
                return null;
            previous = FindReplaceable(state, request, key, returning ? replaced : null, now);
            if (previous is null)
                return null;
            aborts.AddRange(previous.Aborts);
            state.Slots.Remove(previous);
            state.Replaced[previous.Key] = new Replacement(previous.StartedUtc, now);
        }

        state.Replaced.Remove(key);
        var slot = new Slot(key, request.Title, request.From.UserAgent, request.Kind, returning ? replaced!.StartedUtc : now)
        {
            LastUtc = now,
            TookOverFrom = previous?.Key,
            Returns = previous is not null && returning ? previous.Returns + 1 : 0,
            // The older of two devices has its place back from one that is still connected. Leave it alone for a while.
            ContestedUntil = previous is { Open: > 0 } ? now + ContestedFor : null,
        };
        state.Slots.Add(slot);
        return Join(slot, request, now);
    }

    /// <summary>The stream this request may take the place of, because the same viewer most likely left it.</summary>
    private static Slot? FindReplaceable(LoginState state, OpenRequest request, (string? Address, string StreamKey) key, Replacement? returning, DateTimeOffset now)
    {
        // The stream that took this one's place is still connected, so there are two devices and this one was first.
        if (returning is not null && state.Slots.FirstOrDefault(x => x.TookOverFrom == key && x.Open > 0) is { } intruder)
            return intruder;

        var candidate = state.Slots
            .Where(x => x.Kind != LoginStreamKind.Live && x.Open == 0 && request.From.Address is not null && x.Address == request.From.Address)
            .MinBy(x => x.LastUtc);
        if (candidate is null)
            return null;

        // Both keep coming back: two devices. Only the one that started first may still return, and the other one's
        // attempts keep protecting it, whatever it asks for.
        var newer = returning is null || returning.StartedUtc > candidate.StartedUtc;
        if (newer && (candidate.ContestedUntil > now || (returning is not null && candidate.Returns + 1 >= MaxReturns)))
        {
            candidate.ContestedUntil = now + ContestedFor;
            return null;
        }

        return candidate;
    }

    private LoginStreamLease Join(Slot slot, OpenRequest request, DateTimeOffset now)
    {
        slot.LastUtc = now;
        if (request.Kind == LoginStreamKind.Segmented)
            return new LoginStreamLease(null, () => Touch(slot));

        slot.Open++;
        if (request.Abort is { } abort)
            slot.Aborts.Add(abort);
        return new LoginStreamLease(bytes => { lock (_gate) slot.BytesSent = bytes; }, () => Close(request.LoginId, slot, request.Abort));
    }

    private void Touch(Slot slot)
    {
        lock (_gate)
            slot.LastUtc = time.GetUtcNow();
    }

    private void Close(string loginId, Slot slot, Action? abort)
    {
        lock (_gate)
        {
            slot.Open--;
            slot.LastUtc = time.GetUtcNow();
            if (abort is not null)
                slot.Aborts.Remove(abort);
            if (slot.Kind == LoginStreamKind.Live)
                State(loginId).Slots.Remove(slot);
        }
    }

    internal Dictionary<object, long> LiveProgress(string loginId)
    {
        lock (_gate)
            return State(loginId).Slots.Where(x => x.Kind == LoginStreamKind.Live && x.BytesSent is not null).ToDictionary(object (x) => x, x => x.BytesSent!());
    }

    /// <summary>Ends one live stream that received nothing since <paramref name="before"/> was taken. False when there is none.</summary>
    internal bool EndStalled(string loginId, Dictionary<object, long> before)
    {
        Slot? stalled;
        lock (_gate)
        {
            var state = State(loginId);
            stalled = state.Slots.FirstOrDefault(x => x.BytesSent is not null && before.TryGetValue(x, out var sent) && x.BytesSent() == sent);
            if (stalled is not null)
                state.Slots.Remove(stalled);
        }

        foreach (var abort in stalled?.Aborts.ToList() ?? [])
            abort();
        return stalled is not null;
    }

    private void Refuse(OpenRequest request)
    {
        lock (_gate)
            State(request.LoginId).LastRefusal = new LoginRefusal(request.Title, request.From.Address, request.From.UserAgent, time.GetUtcNow());
    }

    private LoginState State(string loginId)
    {
        if (!_logins.TryGetValue(loginId, out var state))
            _logins[loginId] = state = new LoginState();
        return state;
    }

    private sealed record Replacement(DateTimeOffset StartedUtc, DateTimeOffset AtUtc);

    private sealed class LoginState
    {
        public List<Slot> Slots { get; } = [];
        public Dictionary<(string? Address, string StreamKey), Replacement> Replaced { get; } = [];
        public (LoginUse Use, DateTimeOffset AtUtc)? LastUse { get; set; }
        public LoginRefusal? LastRefusal { get; set; }

        public void Prune(DateTimeOffset now)
        {
            Slots.RemoveAll(x => x.Open == 0 && now - x.LastUtc >= IdleAfter);
            foreach (var old in Replaced.Where(x => now - x.Value.AtUtc >= ReturnWindow).Select(x => x.Key).ToList())
                Replaced.Remove(old);
        }
    }

    private sealed class Slot((string? Address, string StreamKey) key, string title, string? userAgent, LoginStreamKind kind, DateTimeOffset startedUtc)
    {
        public (string? Address, string StreamKey) Key { get; } = key;
        public string? Address => Key.Address;
        public string Title { get; } = title;
        public string? UserAgent { get; } = userAgent;
        public LoginStreamKind Kind { get; } = kind;
        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public DateTimeOffset LastUtc { get; set; }
        public int Open { get; set; }
        public List<Action> Aborts { get; } = [];
        public Func<long>? BytesSent { get; set; }
        public (string? Address, string StreamKey)? TookOverFrom { get; init; }
        public int Returns { get; init; }
        public DateTimeOffset? ContestedUntil { get; set; }
    }
}

/// <summary>A stream that counts towards its login's limit until this is disposed.</summary>
public sealed class LoginStreamLease(Action<Func<long>>? setProgress, Action? close) : IDisposable
{
    internal static readonly LoginStreamLease Uncounted = new(null, null);
    private int _closed;

    /// <summary>Lets a new device take the place of this live connection once nothing gets through to it any more.</summary>
    public void TrackProgress(Func<long> bytesSent) => setProgress?.Invoke(bytesSent);

    public void Dispose()
    {
        if (close is not null && Interlocked.Exchange(ref _closed, 1) == 0)
            close();
    }
}
