using System.Security.Cryptography;
using System.Text;
using M3Undle.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Security;

/// <summary>
/// Creates the first administrator from the web UI. Whoever opens a new install first could otherwise take it over, and
/// behind Docker or a proxy every visitor can seem to be on the home network. So it asks for a code from the log.
/// </summary>
public sealed class AdminSetup(IServiceScopeFactory scopeFactory, TimeProvider time, ILogger<AdminSetup> logger)
{
    private const int CodeLength = 8;
    private const int TriesPerMinute = 10;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _code = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", CodeLength);
    private DateTimeOffset _minuteStarted;
    private int _wrongTries;
    private int _logged;

    internal string Code => _code;

    public async Task<bool> IsNeededAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return !await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.AnyAsync(cancellationToken);
    }

    /// <summary>Writes the code to the log, once.</summary>
    public void LogCode()
    {
        if (Interlocked.Exchange(ref _logged, 1) == 0)
            logger.LogWarning(
                "No administrator exists yet, so the web UI is locked. Open it in a browser and create one with this setup code: {SetupCode}", _code);
    }

    /// <summary>Returns the new administrator, or what is wrong with the request.</summary>
    public async Task<(ApplicationUser? User, string? Error)> CreateAsync(
        string code, string username, string password, UserManager<ApplicationUser> users, CancellationToken cancellationToken)
    {
        // One at a time, so two visitors can't both become the first administrator.
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!await IsNeededAsync(cancellationToken))
                return (null, "An administrator already exists. Sign in instead.");

            var now = time.GetUtcNow();
            if (now - _minuteStarted >= TimeSpan.FromMinutes(1))
                (_minuteStarted, _wrongTries) = (now, 0);
            if (_wrongTries >= TriesPerMinute)
                return (null, "Too many wrong codes. Wait a minute and try again.");

            var given = code.Trim().ToUpperInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(_code)))
            {
                _wrongTries++;
                return (null, "That is not the setup code. It is in M3Undle's log, and changes at every restart.");
            }

            var name = username.Trim();
            var user = new ApplicationUser { UserName = name, Email = name, EmailConfirmed = true };
            var result = await users.CreateAsync(user, password);
            if (!result.Succeeded)
                return (null, string.Join(" ", result.Errors.Select(x => x.Description)));

            logger.LogInformation("The first administrator was created in the web UI.");
            return (user, null);
        }
        finally
        {
            _gate.Release();
        }
    }
}
