using M3Undle.Web.Api;
using M3Undle.Web.Application;
using M3Undle.Web.Observability;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace M3Undle.Web.Security;

/// <summary>
/// An optional extra port that serves playlists, guides and streams and nothing else, so it can be opened to the
/// internet while the web UI stays private. A login is always required on it.
/// </summary>
public sealed class PlaybackPort(int? port)
{
    public const string PortVariable = "M3UNDLE_PLAYBACK_PORT";
    public const string BaseUrlVariable = "M3UNDLE_PLAYBACK_BASE_URL";

    /// <summary>The port, or null when it is not configured.</summary>
    public int? Port { get; } = port;

    /// <summary>
    /// True when the request came in on this port. This is the port of the connection itself; the Host and forwarded
    /// headers come from the client and never decide it.
    /// </summary>
    public bool Received(HttpContext context) => Port is { } port && context.Connection.LocalPort == port;

    /// <summary>The port this app can reach its own internal addresses on. They are not served on the playback port.</summary>
    public int InternalPort(HttpContext context)
    {
        if (!Received(context))
            return context.Connection.LocalPort;

        var addresses = context.RequestServices.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        return addresses
            .Where(x => x.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            .Select(x => BindingAddress.Parse(x).Port)
            .FirstOrDefault(x => x != Port, context.Connection.LocalPort);
    }

    public static PlaybackPort Read(EnvironmentVariableService env) => Parse(env.GetValue(PortVariable));

    internal static PlaybackPort Parse(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrEmpty(value))
            return new PlaybackPort(null);

        return int.TryParse(value, out var port) && port is > 0 and <= 65535
            ? new PlaybackPort(port)
            : throw new InvalidOperationException($"{PortVariable} is '{value}'. Use a port number from 1 to 65535, or remove it.");
    }

    /// <summary>Every address to listen on: the ones already configured, and this port.</summary>
    public string ListenUrls(IConfiguration configuration)
    {
        // The same order the web host uses: URLs win over ports.
        List<string> urls = [.. Split(configuration[WebHostDefaults.ServerUrlsKey])];
        if (urls.Count == 0)
        {
            urls.AddRange(Split(configuration[WebHostDefaults.HttpPortsKey]).Select(x => $"http://*:{x}"));
            urls.AddRange(Split(configuration[WebHostDefaults.HttpsPortsKey]).Select(x => $"https://*:{x}"));
        }
        if (urls.Count == 0)
            urls.Add("http://localhost:5000");

        if (urls.Any(x => BindingAddress.Parse(x).Port == Port))
            throw new InvalidOperationException(
                $"{PortVariable} is {Port}, but the web UI already uses that port. Choose a port that is not in ASPNETCORE_URLS or ASPNETCORE_HTTP_PORTS.");

        return string.Join(';', urls.Append($"http://*:{Port}"));
    }

    private static string[] Split(string? value)
        => value?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}

/// <summary>Marks addresses that need a login even while logins are not required elsewhere.</summary>
internal sealed class LoginAlwaysRequired
{
    public static bool For(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<LoginAlwaysRequired>() is not null;
}

public static class PlaybackPortExtensions
{
    /// <summary>
    /// Gives the playback port a pipeline and routes of its own. The web UI, API, metrics, health checks and HDHomeRun
    /// are not mapped in it, so a page or API added later stays private unless it is added here.
    /// </summary>
    public static void UsePlaybackPort(this WebApplication app, string corsPolicy)
    {
        var playback = app.Services.GetRequiredService<PlaybackPort>();
        if (playback.Port is not { } port)
            return;

        app.MapWhen(playback.Received, branch =>
        {
            // A CDN in front keeps movie files by default. The address contains the login, so its copy would still play
            // after the login is disabled, and without counting as a stream.
            branch.Use((context, next) =>
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Task.CompletedTask;
                });
                return next(context);
            });
            branch.UseRouting();
            branch.UseMiddleware<HttpMetricsMiddleware>();
            branch.UseCors(corsPolicy);
            branch.UseEndpoints(endpoints =>
            {
                var routes = endpoints.MapGroup(string.Empty).WithMetadata(new LoginAlwaysRequired());
                routes.MapPlaybackEndpoints();
                routes.MapXtreamEndpoints();
            });
        });

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            if (addresses.Any(x => x.EndsWith($":{port}", StringComparison.Ordinal)))
                app.Logger.LogInformation("Playback-only port {Port} is open. It serves playlists, guides and streams, and always needs a login.", port);
            else
                app.Logger.LogError("Playback-only port {Port} is not open. A Kestrel:Endpoints setting replaces the ports M3Undle listens on, so add this port there.", port);
        });
    }
}
