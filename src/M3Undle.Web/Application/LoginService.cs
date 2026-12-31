using System.Security.Cryptography;
using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

/// <summary>Playback logins: one per TV or app, each opening exactly one profile.</summary>
public sealed class LoginService(IServiceScopeFactory scopeFactory, LoginActivity activity)
{
    public const int MaxStreamLimit = 1000;
    public const string LoginMissing = "Login not found.";
    private const int MinPasswordLength = 8;
    private const int MaxLength = 100;

    // Many players put the username and password into the address without escaping them.
    private const string UnsafeInAddresses = "/\\%&#?+:\"'<>";

    private readonly PasswordHasher<string> _passwordHasher = new();

    /// <summary>False when no device can play anything while logins are required.</summary>
    public async Task<bool> AnyEnabledAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().EndpointCredentials.AnyAsync(x => x.Enabled, ct);
    }

    public async Task<List<LoginDto>> ListAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var rows = await db.EndpointCredentials
            .AsNoTracking()
            .OrderBy(x => x.CreatedUtc)
            .Select(x => new { Login = x, Profile = x.Bindings.Select(b => b.ActiveProfile).FirstOrDefault() })
            .ToListAsync(ct);
        var defaultMaxStreams = await db.SiteSettings.Select(x => x.LoginMaxStreams).FirstOrDefaultAsync(ct);
        return rows.Select(x =>
            {
                // The saved values can be a few minutes old.
                var live = activity.LastUse(x.Login.EndpointCredentialId);
                return new LoginDto(
                    x.Login.EndpointCredentialId, x.Login.DisplayName ?? x.Login.Username, x.Login.Username,
                    x.Profile?.ProfileId, x.Profile?.Name, x.Profile?.Enabled ?? true,
                    x.Login.Enabled, live?.AtUtc.UtcDateTime ?? x.Login.LastUsedUtc, x.Login.CreatedUtc,
                    x.Login.MaxStreams, x.Login.MaxStreams ?? defaultMaxStreams,
                    live is null ? x.Login.LastEndpoint : live.Value.Use.Endpoint,
                    live is null ? x.Login.LastAddress : live.Value.Use.Address,
                    live is null ? x.Login.LastUserAgent : live.Value.Use.UserAgent,
                    activity.Streams(x.Login.EndpointCredentialId), activity.LastRefusal(x.Login.EndpointCredentialId));
            })
            .ToList();
    }

    public async Task<(string? LoginId, string? Error)> CreateAsync(SaveLoginRequest request, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        if (string.IsNullOrEmpty(request.Password))
            return (null, "A new login needs a password.");
        if (string.IsNullOrWhiteSpace(request.ProfileId))
            return (null, "Choose the profile this login opens.");
        if (await ValidateAsync(db, request, exceptId: null, ct) is { } error)
            return (null, error);

        var now = DateTime.UtcNow;
        var login = new EndpointCredential
        {
            EndpointCredentialId = Guid.NewGuid().ToString(), AuthType = "password", CreatedUtc = now,
            Bindings =
            [
                new EndpointAccessBinding
                {
                    EndpointAccessBindingId = Guid.NewGuid().ToString(), Enabled = true, CreatedUtc = now, UpdatedUtc = now,
                    VirtualTunerId = await db.EndpointAccessBindings.Select(x => x.VirtualTunerId).FirstOrDefaultAsync(ct) ?? "hdhr-main",
                },
            ],
        };
        Apply(login, request, now);
        db.EndpointCredentials.Add(login);
        await db.SaveChangesAsync(ct);
        return (login.EndpointCredentialId, null);
    }

    public async Task<string?> UpdateAsync(string loginId, SaveLoginRequest request, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var login = await db.EndpointCredentials.Include(x => x.Bindings).SingleOrDefaultAsync(x => x.EndpointCredentialId == loginId, ct);
        if (login is null)
            return LoginMissing;

        var now = DateTime.UtcNow;
        if (login.Bindings.Count == 0)
        {
            db.EndpointAccessBindings.Add(new EndpointAccessBinding
            {
                EndpointAccessBindingId = Guid.NewGuid().ToString(), Credential = login, VirtualTunerId = "hdhr-main",
                Enabled = true, CreatedUtc = now, UpdatedUtc = now,
            });
        }

        // Only a login that already follows the active profile may go on doing so.
        if (string.IsNullOrWhiteSpace(request.ProfileId) && login.Bindings.Any(x => x.ActiveProfileId is not null))
            return "Choose the profile this login opens.";
        if (await ValidateAsync(db, request, loginId, ct) is { } error)
            return error;

        Apply(login, request, now);
        await db.SaveChangesAsync(ct);
        return null;
    }

    public async Task<string?> DeleteAsync(string loginId, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.EndpointCredentials.Where(x => x.EndpointCredentialId == loginId).ExecuteDeleteAsync(ct) == 0 ? LoginMissing : null;
    }

    /// <summary>
    /// Why a profile can't be deleted, or null. Its logins would otherwise fall back to the active profile,
    /// and a kids TV would suddenly get everything.
    /// </summary>
    internal static async Task<string?> DescribeProfileUseAsync(ApplicationDbContext db, string profileId, CancellationToken ct)
    {
        var names = await db.EndpointAccessBindings
            .Where(x => x.ActiveProfileId == profileId)
            .Select(x => x.Credential.DisplayName ?? x.Credential.Username)
            .ToListAsync(ct);
        return names.Count == 0
            ? null
            : $"This profile is used by {(names.Count == 1 ? "the login" : "the logins")} {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}. "
              + (names.Count == 1 ? "Give it another profile or delete it first." : "Give them another profile or delete them first.");
    }

    /// <summary>A password that is easy to type with a TV remote: no capitals and no characters that look alike.</summary>
    public static string GeneratePassword() => RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 12);

    public static string PlaylistAddress(string baseUrl, string username, string password) =>
        WithLogin($"{baseUrl.TrimEnd('/')}/m3u/m3undle.m3u", username, password);

    public static string GuideAddress(string baseUrl, string username, string password) =>
        WithLogin($"{baseUrl.TrimEnd('/')}/xmltv/m3undle.xml", username, password);

    private static string WithLogin(string url, string username, string password) =>
        QueryHelpers.AddQueryString(url, new Dictionary<string, string?> { ["username"] = username, ["password"] = password });

    private void Apply(EndpointCredential login, SaveLoginRequest request, DateTime now)
    {
        login.DisplayName = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim();
        login.Username = request.Username.Trim();
        login.NormalizedUsername = EndpointSecurityService.NormalizeUsername(request.Username);
        login.Enabled = request.Enabled;
        login.MaxStreams = request.MaxStreams;
        login.UpdatedUtc = now;
        if (!string.IsNullOrEmpty(request.Password))
            login.PasswordHash = _passwordHasher.HashPassword("endpoint", request.Password);

        foreach (var binding in login.Bindings)
        {
            binding.ActiveProfileId = string.IsNullOrWhiteSpace(request.ProfileId) ? null : request.ProfileId;
            binding.Enabled = true;
            binding.UpdatedUtc = now;
        }
    }

    private static async Task<string?> ValidateAsync(ApplicationDbContext db, SaveLoginRequest request, string? exceptId, CancellationToken ct)
    {
        var current = exceptId is null
            ? null
            : await db.EndpointCredentials.Where(x => x.EndpointCredentialId == exceptId).Select(x => x.Username).SingleOrDefaultAsync(ct);
        var username = request.Username?.Trim() ?? string.Empty;
        if (username.Length == 0)
            return "Username is required.";
        if (username.Length > MaxLength || request.Name?.Trim().Length > MaxLength || request.Password?.Length > MaxLength)
            return $"Names and passwords can be {MaxLength} characters at most.";
        if (request.Name?.Any(char.IsControl) == true)
            return "The name must not contain control characters.";
        if (request.MaxStreams is < 0 or > MaxStreamLimit)
            return $"The stream limit must be between 0 and {MaxStreamLimit}.";
        // An older username stays valid until it is changed.
        if (username != current && !IsSafeInAddress(username))
            return UnsafeMessage("The username");

        if (!string.IsNullOrEmpty(request.Password))
        {
            if (request.Password.Length < MinPasswordLength)
                return $"The password needs at least {MinPasswordLength} characters.";
            if (!IsSafeInAddress(request.Password))
                return UnsafeMessage("The password");
        }

        var normalized = EndpointSecurityService.NormalizeUsername(username);
        if (await db.EndpointCredentials.AnyAsync(x => x.NormalizedUsername == normalized && x.EndpointCredentialId != exceptId, ct))
            return $"The username '{username}' is already in use.";

        if (!string.IsNullOrWhiteSpace(request.ProfileId) && !await db.Profiles.AnyAsync(x => x.ProfileId == request.ProfileId, ct))
            return "The profile does not exist.";

        return null;
    }

    private static bool IsSafeInAddress(string value) => value.All(c => c is > ' ' and <= '~' && !UnsafeInAddresses.Contains(c));

    private static string UnsafeMessage(string what) =>
        $"{what} can only use plain letters, digits and symbols, without spaces or any of {string.Join(' ', UnsafeInAddresses.ToCharArray())} because many players put it in an address.";
}
