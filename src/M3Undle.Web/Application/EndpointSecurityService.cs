using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

public sealed record EndpointSecuritySettings(
    bool Enabled,
    string? Username,
    bool HasCredential,
    string? ActiveProfileId,
    string? VirtualTunerId,
    bool XtreamCompatibilityEnabled,
    int LoginCount = 0,
    int DefaultMaxStreams = 0);

public sealed record EndpointBindingState(string? ActiveProfileId, string? VirtualTunerId);

public sealed record UpdateEndpointSecurityCommand(
    bool Enabled,
    string? Username,
    string? Password,
    string? ActiveProfileId,
    string? VirtualTunerId,
    bool XtreamCompatibilityEnabled,
    int? DefaultMaxStreams = null, // null leaves it as it is, 0 is unlimited
    bool ConfirmWithoutLogins = false); // needed to turn the requirement off

public sealed record EndpointSecurityUpdateResult(
    bool Succeeded,
    string? Error,
    EndpointSecuritySettings Settings);

public interface IEndpointSecurityService
{
    ValueTask<bool> IsEnabledAsync(CancellationToken cancellationToken);
    /// <summary>False when HDHomeRun works without a login. The allowed networks then decide who can use it.</summary>
    ValueTask<bool> IsHdhrLoginRequiredAsync(CancellationToken cancellationToken);
    ValueTask<bool> IsXtreamEnabledAsync(CancellationToken cancellationToken);
    Task<EndpointSecuritySettings> GetSettingsAsync(CancellationToken cancellationToken);
    Task<EndpointBindingState?> GetBindingAsync(string credentialId, CancellationToken cancellationToken);
    Task<EndpointSecurityUpdateResult> UpdateAsync(UpdateEndpointSecurityCommand command, CancellationToken cancellationToken);
}

public sealed class EndpointSecurityService(ApplicationDbContext db) : IEndpointSecurityService
{
    private readonly PasswordHasher<string> _passwordHasher = new();

    public async ValueTask<bool> IsEnabledAsync(CancellationToken cancellationToken)
    {
        var site = await EnsureSiteSettingsAsync(cancellationToken);
        return site.EndpointSecurityEnabled;
    }

    public async ValueTask<bool> IsHdhrLoginRequiredAsync(CancellationToken cancellationToken)
    {
        var site = await EnsureSiteSettingsAsync(cancellationToken);
        return site.EndpointSecurityEnabled && site.HdhrPasswordRequired;
    }

    public async ValueTask<bool> IsXtreamEnabledAsync(CancellationToken cancellationToken)
    {
        var site = await EnsureSiteSettingsAsync(cancellationToken);
        return site.XtreamCompatibilityEnabled;
    }

    public async Task<EndpointSecuritySettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        var site = await EnsureSiteSettingsAsync(cancellationToken);
        var credential = await db.EndpointCredentials
            .AsNoTracking()
            .OrderBy(x => x.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        EndpointAccessBinding? binding = null;
        if (credential is not null)
        {
            binding = await db.EndpointAccessBindings
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.EndpointCredentialId == credential.EndpointCredentialId, cancellationToken);
        }

        return new EndpointSecuritySettings(
            Enabled: site.EndpointSecurityEnabled,
            Username: credential?.Username,
            HasCredential: credential is not null,
            ActiveProfileId: binding?.ActiveProfileId,
            VirtualTunerId: binding?.VirtualTunerId,
            XtreamCompatibilityEnabled: site.XtreamCompatibilityEnabled,
            LoginCount: await db.EndpointCredentials.CountAsync(cancellationToken),
            DefaultMaxStreams: site.LoginMaxStreams);
    }

    public async Task<EndpointBindingState?> GetBindingAsync(string credentialId, CancellationToken cancellationToken)
    {
        var binding = await db.EndpointAccessBindings
            .AsNoTracking()
            .Where(x => x.Enabled && x.EndpointCredentialId == credentialId)
            .Select(x => new EndpointBindingState(x.ActiveProfileId, x.VirtualTunerId))
            .FirstOrDefaultAsync(cancellationToken);

        return binding;
    }

    public async Task<EndpointSecurityUpdateResult> UpdateAsync(UpdateEndpointSecurityCommand command, CancellationToken cancellationToken)
    {
        var site = await EnsureSiteSettingsAsync(cancellationToken);

        var credential = await db.EndpointCredentials
            .OrderBy(x => x.CreatedUtc)
            .FirstOrDefaultAsync(cancellationToken);

        // This command can't say which login it means, so it only edits the first one while it is the only one.
        if ((!string.IsNullOrWhiteSpace(command.Username) || !string.IsNullOrWhiteSpace(command.Password) || !string.IsNullOrWhiteSpace(command.ActiveProfileId))
            && await db.EndpointCredentials.Skip(1).AnyAsync(cancellationToken))
            return await BuildFailureAsync("Multiple logins exist. Change them on the Logins page or with /api/v1/logins.", cancellationToken);

        if (command.DefaultMaxStreams is < 0 or > LoginService.MaxStreamLimit)
            return await BuildFailureAsync($"The default stream limit must be between 0 and {LoginService.MaxStreamLimit}.", cancellationToken);

        if (!command.Enabled && site.EndpointSecurityEnabled && !command.ConfirmWithoutLogins)
            return await BuildFailureAsync(
                "Without logins, anyone who can reach M3Undle can watch. To turn them off anyway, send confirmWithoutLogins: true.", cancellationToken);

        var now = DateTime.UtcNow;
        // It is on from the start, before the first login exists. Only turning it on again needs a login that works.
        var turningOn = command.Enabled && !site.EndpointSecurityEnabled;

        var shouldCreateCredential = credential is null &&
                                     (turningOn ||
                                      !string.IsNullOrWhiteSpace(command.Username) ||
                                      !string.IsNullOrWhiteSpace(command.Password));

        if (shouldCreateCredential)
        {
            if (string.IsNullOrWhiteSpace(command.Username) && string.IsNullOrWhiteSpace(command.Password))
                return await BuildFailureAsync("No login exists yet. Create one on the Logins page first.", cancellationToken);

            if (string.IsNullOrWhiteSpace(command.Username))
            {
                return await BuildFailureAsync("username is required when creating endpoint credentials.", cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(command.Password))
            {
                return await BuildFailureAsync("password is required when creating endpoint credentials.", cancellationToken);
            }

            var username = command.Username.Trim();
            var normalized = NormalizeUsername(username);
            var duplicate = await db.EndpointCredentials
                .AsNoTracking()
                .AnyAsync(x => x.NormalizedUsername == normalized, cancellationToken);
            if (duplicate)
                return await BuildFailureAsync($"username '{username}' is already in use.", cancellationToken);

            credential = new EndpointCredential
            {
                EndpointCredentialId = Guid.NewGuid().ToString(),
                Username = username,
                NormalizedUsername = normalized,
                PasswordHash = _passwordHasher.HashPassword("endpoint", command.Password),
                Enabled = true,
                AuthType = "password",
                CreatedUtc = now,
                UpdatedUtc = now,
            };
            db.EndpointCredentials.Add(credential);
        }
        else if (credential is not null)
        {
            if (!string.IsNullOrWhiteSpace(command.Username))
            {
                var username = command.Username.Trim();
                var normalized = NormalizeUsername(username);
                var duplicate = await db.EndpointCredentials
                    .AsNoTracking()
                    .AnyAsync(x => x.NormalizedUsername == normalized && x.EndpointCredentialId != credential.EndpointCredentialId, cancellationToken);
                if (duplicate)
                    return await BuildFailureAsync($"username '{username}' is already in use.", cancellationToken);

                credential.Username = username;
                credential.NormalizedUsername = normalized;
                credential.UpdatedUtc = now;
            }

            if (!string.IsNullOrWhiteSpace(command.Password))
            {
                credential.PasswordHash = _passwordHasher.HashPassword("endpoint", command.Password);
                credential.UpdatedUtc = now;
            }

        }

        if (turningOn && credential is null)
            return await BuildFailureAsync("No login exists yet. Create one on the Logins page first.", cancellationToken);

        if (turningOn && credential is { Enabled: false } && !await db.EndpointCredentials.AnyAsync(x => x.Enabled, cancellationToken))
            return await BuildFailureAsync("Every login is disabled. Enable one first, or no device can play anything.", cancellationToken);

        if (command.Enabled && credential is { PasswordHash.Length: 0 })
            return await BuildFailureAsync("Endpoint credential password is not configured.", cancellationToken);

        if (!string.IsNullOrWhiteSpace(command.ActiveProfileId))
        {
            var profileExists = await db.Profiles
                .AsNoTracking()
                .AnyAsync(x => x.ProfileId == command.ActiveProfileId && x.Enabled, cancellationToken);
            if (!profileExists)
                return await BuildFailureAsync("The selected active profile does not exist or is disabled.", cancellationToken);
        }

        if (credential is not null)
        {
            var binding = await db.EndpointAccessBindings
                .FirstOrDefaultAsync(x => x.EndpointCredentialId == credential.EndpointCredentialId, cancellationToken);

            if (binding is null)
            {
                binding = new EndpointAccessBinding
                {
                    EndpointAccessBindingId = Guid.NewGuid().ToString(),
                    EndpointCredentialId = credential.EndpointCredentialId,
                    VirtualTunerId = "hdhr-main",
                    Enabled = true,
                    CreatedUtc = now,
                    UpdatedUtc = now,
                };
                db.EndpointAccessBindings.Add(binding);
            }

            if (command.ActiveProfileId is not null)
                binding.ActiveProfileId = string.IsNullOrWhiteSpace(command.ActiveProfileId) ? null : command.ActiveProfileId.Trim();

            if (command.VirtualTunerId is not null)
            {
                binding.VirtualTunerId = string.IsNullOrWhiteSpace(command.VirtualTunerId)
                    ? "hdhr-main"
                    : command.VirtualTunerId.Trim();
                foreach (var other in await db.EndpointAccessBindings.ToListAsync(cancellationToken))
                    other.VirtualTunerId = binding.VirtualTunerId;
            }

            binding.Enabled = true;
            binding.UpdatedUtc = now;
        }

        site.EndpointSecurityEnabled = command.Enabled;
        site.XtreamCompatibilityEnabled = command.XtreamCompatibilityEnabled;
        site.LoginMaxStreams = command.DefaultMaxStreams ?? site.LoginMaxStreams;
        await db.SaveChangesAsync(cancellationToken);

        var settings = await GetSettingsAsync(cancellationToken);
        return new EndpointSecurityUpdateResult(true, null, settings);
    }

    private async Task<EndpointSecurityUpdateResult> BuildFailureAsync(string message, CancellationToken cancellationToken)
        => new(false, message, await GetSettingsAsync(cancellationToken));

    private async Task<SiteSettings> EnsureSiteSettingsAsync(CancellationToken cancellationToken)
    {
        var site = await db.SiteSettings.FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (site is not null)
            return site;

        site = new SiteSettings
        {
            Id = 1,
        };
        db.SiteSettings.Add(site);
        await db.SaveChangesAsync(cancellationToken);
        return site;
    }

    internal static string NormalizeUsername(string username) => username.Trim().ToUpperInvariant();
}
