using M3Undle.Web.Application;
using M3Undle.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace M3Undle.Web.Tests.TestSupport;

/// <summary>Turns off the sign-in and the playback logins, for tests that are about something else.</summary>
internal static class OpenAccess
{
    public static IServiceCollection RunWithoutPasswords(this IServiceCollection services) => services.AddHostedService<Opener>();

    private sealed class Opener(IServiceScopeFactory scopeFactory, ISiteSettingsService siteSettings) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SiteSettings
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.EndpointSecurityEnabled, false), cancellationToken);
            await siteSettings.SetAuthenticationEnabledAsync(false, cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
