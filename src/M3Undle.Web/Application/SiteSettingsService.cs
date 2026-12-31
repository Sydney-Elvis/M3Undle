using M3Undle.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Application;

public interface ISiteSettingsService
{
    /// <summary>True when the web UI and API need a sign-in. Only an administrator can turn this off.</summary>
    ValueTask<bool> GetAuthenticationEnabledAsync();

    /// <summary>True when M3UNDLE_AUTH_ENABLED=true keeps sign-in on, so it can't be turned off in the UI.</summary>
    bool AuthenticationForcedOn { get; }

    Task SetAuthenticationEnabledAsync(bool enabled, CancellationToken cancellationToken);
}

public sealed class SiteSettingsService(EnvironmentVariableService env, IServiceScopeFactory scopeFactory) : ISiteSettingsService
{
    // Read on every request of the UI and API, and only changed here.
    private bool? _enabled;

    public bool AuthenticationForcedOn
        => string.Equals(env.GetValue("M3UNDLE_AUTH_ENABLED")?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public async ValueTask<bool> GetAuthenticationEnabledAsync()
    {
        if (AuthenticationForcedOn)
            return true;

        if (_enabled is not { } enabled)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var stored = await db.SiteSettings.AsNoTracking().Where(x => x.Id == 1).Select(x => (bool?)x.AuthenticationEnabled).FirstOrDefaultAsync();
            _enabled = enabled = stored ?? true;
        }

        return enabled;
    }

    public async Task SetAuthenticationEnabledAsync(bool enabled, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.SiteSettings.Where(x => x.Id == 1).ExecuteUpdateAsync(x => x.SetProperty(y => y.AuthenticationEnabled, enabled), cancellationToken);
        _enabled = enabled;
    }
}
