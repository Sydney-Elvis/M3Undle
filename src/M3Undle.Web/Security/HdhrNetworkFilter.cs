using System.Net;
using M3Undle.Web.Application;
using M3Undle.Web.Observability;

namespace M3Undle.Web.Security;

internal sealed class HdhrNetworkFilter(
    IHdHomeRunSettingsService hdhrSettings,
    IEndpointSecurityService endpointSecurity,
    ILogger<HdhrNetworkFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var allowedNetworks = await hdhrSettings.GetAllowedNetworksAsync(http.RequestAborted);

        // An empty list means everyone, except where HDHomeRun is the only thing that needs no login.
        if (string.IsNullOrWhiteSpace(allowedNetworks)
            && (!await endpointSecurity.IsEnabledAsync(http.RequestAborted) || await endpointSecurity.IsHdhrLoginRequiredAsync(http.RequestAborted)))
            return await next(context);

        var remoteIp = http.Connection.RemoteIpAddress;

        if (remoteIp is null)
        {
            logger.LogWarning("HDHR access denied — could not determine remote IP.");
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (IPAddress.IsLoopback(remoteIp))
            return await next(context);

        var normalized = remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4() : remoteIp;

        foreach (var network in ParseNetworks(allowedNetworks ?? string.Empty))
        {
            if (network.Contains(normalized))
                return await next(context);
        }

        logger.LogWarning(
            "HDHR access denied from {RemoteIp} — not in allowed networks.",
            remoteIp);
        http.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    internal static string[] Split(string? value)
        => value?.Split(['\r', '\n', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static IEnumerable<ParsedIpNetwork> ParseNetworks(string value)
    {
        foreach (var part in Split(value))
        {
            if (ParsedIpNetwork.TryParse(part, out var network))
                yield return network;
        }
    }
}
