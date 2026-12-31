using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace M3Undle.Web.Security;

/// <summary>
/// Slows down guessing of playback passwords. Wrong passwords use up a small allowance per address and login that
/// refills over time. A password that was right before is recognised without using any, so a TV that has it keeps
/// working while someone else guesses, even from the same address.
/// </summary>
internal sealed class LoginGuard(TimeProvider time)
{
    internal const int Allowance = 10;
    internal static readonly TimeSpan RefillInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LastUsedInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LastUsedRetryInterval = TimeSpan.FromMinutes(1);
    private const int PruneAbove = 1_000;

    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<string, (string PasswordHash, byte[] Fingerprint)> _verified = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastUsedWrites = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Address, string LoginId), (double Left, DateTimeOffset At)> _allowances = [];

    /// <summary>True when this password was already checked against the login's current password hash.</summary>
    public bool IsVerified(string loginId, string passwordHash, string password)
        => _verified.TryGetValue(loginId, out var known)
           && known.PasswordHash == passwordHash
           && CryptographicOperations.FixedTimeEquals(known.Fingerprint, Fingerprint(password));

    public void MarkVerified(string loginId, string passwordHash, string password)
        => _verified[loginId] = (passwordHash, Fingerprint(password));

    /// <summary>Takes one try from the allowance. Give it back with <see cref="Refund"/> when the password was right.</summary>
    public bool TryTake(string address, string loginId)
    {
        lock (_allowances)
        {
            var now = time.GetUtcNow();
            if (_allowances.Count > PruneAbove)
            {
                foreach (var full in _allowances.Where(x => Refill(x.Value, now) >= Allowance).Select(x => x.Key).ToList())
                    _allowances.Remove(full);
            }

            var left = _allowances.TryGetValue((address, loginId), out var state) ? Refill(state, now) : Allowance;
            var allowed = left >= 1;
            _allowances[(address, loginId)] = (allowed ? left - 1 : left, now);
            return allowed;
        }
    }

    public void Refund(string address, string loginId)
    {
        lock (_allowances)
        {
            if (_allowances.TryGetValue((address, loginId), out var state))
                _allowances[(address, loginId)] = (Math.Min(Allowance, state.Left + 1), state.At);
        }
    }

    /// <summary>True when the last-used time should be written now: every few minutes, not on every request.</summary>
    public bool ShouldRecordUse(string loginId, DateTime? lastUsedUtc)
    {
        var now = time.GetUtcNow();
        if (lastUsedUtc is { } last && now.UtcDateTime - last < LastUsedInterval)
            return false;
        if (_lastUsedWrites.TryGetValue(loginId, out var tried) && now - tried < LastUsedRetryInterval)
            return false;

        _lastUsedWrites[loginId] = now;
        return true;
    }

    private static double Refill((double Left, DateTimeOffset At) state, DateTimeOffset now)
        => Math.Min(Allowance, state.Left + Math.Max(0, (now - state.At) / RefillInterval));

    private byte[] Fingerprint(string password) => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(password));
}
