using M3Undle.Web.Application;
using M3Undle.Web.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Security;

internal sealed class DbCredentialValidator(ApplicationDbContext db, LoginGuard guard, LoginActivity activity, ILogger<DbCredentialValidator> logger) : ICredentialValidator
{
    private readonly PasswordHasher<string> _passwordHasher = new();

    public async ValueTask<AccessCredential?> ValidateAsync(string username, string password, LoginUse from, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var normalizedUsername = EndpointSecurityService.NormalizeUsername(username);
        var found = await db.EndpointCredentials
            .AsNoTracking()
            .Where(x => x.Enabled && x.AuthType == "password" && x.NormalizedUsername == normalizedUsername)
            .Select(x => new { Login = x, DefaultMaxStreams = db.SiteSettings.Select(s => s.LoginMaxStreams).FirstOrDefault() })
            .FirstOrDefaultAsync(cancellationToken);

        if (found?.Login is not { } entity)
            return null;

        if (string.IsNullOrWhiteSpace(password))
            return null;

        if (!guard.IsVerified(entity.EndpointCredentialId, entity.PasswordHash, password))
        {
            var address = from.Address ?? "unknown";
            if (!guard.TryTake(address, entity.EndpointCredentialId))
            {
                logger.LogWarning(
                    "Too many wrong passwords for login {LoginId} from {Client}. The password was not checked.",
                    entity.EndpointCredentialId,
                    address.ReplaceLineEndings(" "));
                return null;
            }

            if (_passwordHasher.VerifyHashedPassword("endpoint", entity.PasswordHash, password) is PasswordVerificationResult.Failed)
                return null;

            guard.Refund(address, entity.EndpointCredentialId);
            guard.MarkVerified(entity.EndpointCredentialId, entity.PasswordHash, password);
        }

        activity.RecordUse(entity.EndpointCredentialId, from);
        if (guard.ShouldRecordUse(entity.EndpointCredentialId, entity.LastUsedUtc))
            await RecordUseAsync(entity.EndpointCredentialId, from, cancellationToken);

        return new AccessCredential(
            Id: entity.EndpointCredentialId,
            Username: entity.Username,
            PasswordHash: entity.PasswordHash,
            Enabled: entity.Enabled,
            AuthType: AccessCredentialAuthType.UsernamePassword,
            DisplayName: entity.DisplayName,
            MaxStreams: entity.MaxStreams ?? found.DefaultMaxStreams);
    }

    // Never holds up or fails playback: a build may be writing to the database for a while.
    private async Task RecordUseAsync(string loginId, LoginUse use, CancellationToken cancellationToken)
    {
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            db.Database.SetCommandTimeout(1);
            await db.EndpointCredentials
                .Where(x => x.EndpointCredentialId == loginId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.LastUsedUtc, DateTime.UtcNow)
                    .SetProperty(x => x.LastEndpoint, use.Endpoint)
                    .SetProperty(x => x.LastAddress, use.Address)
                    .SetProperty(x => x.LastUserAgent, use.UserAgent), cancellationToken);
        }
        catch (SqliteException ex)
        {
            logger.LogDebug(ex, "The last-used time of login {LoginId} was not saved.", loginId);
        }
        finally
        {
            db.Database.SetCommandTimeout(timeout);
        }
    }
}
