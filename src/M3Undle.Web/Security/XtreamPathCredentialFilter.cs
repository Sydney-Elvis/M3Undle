using M3Undle.Web.Application;

namespace M3Undle.Web.Security;

/// <summary>
/// Endpoint filter for Xtream-style streaming URLs where credentials are embedded
/// in the path: <c>/live/{xtreamUser}/{xtreamPass}/{streamId}</c>.
///
/// Reads the <c>xtreamUser</c> and <c>xtreamPass</c> route values, validates them
/// against the same credential store as the standard query-string/Basic-Auth filter,
/// and stores the resolved access on the <see cref="HttpContext"/> so downstream
/// handlers can call <see cref="ClientAccessHttpContextExtensions.GetResolvedClientAccess"/>.
/// </summary>
internal sealed class XtreamPathCredentialFilter(
    IEndpointSecurityService endpointSecurityService,
    ICredentialValidator credentialValidator,
    IProfileResolver profileResolver,
    ILogger<XtreamPathCredentialFilter> logger)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["EventType"] = "Auth" });
        var routeTemplate = GetRouteTemplate(http, "/live/{xtreamUser}/{xtreamPass}/{streamId}").ReplaceLineEndings(" ");
        var methodForLog = http.Request.Method.ReplaceLineEndings(" ");
        var clientForLog = (http.Connection.RemoteIpAddress?.ToString() ?? "unknown").ReplaceLineEndings(" ");

        var xtreamEnabled = await endpointSecurityService.IsXtreamEnabledAsync(http.RequestAborted);
        if (!xtreamEnabled)
            return TypedResults.NotFound();

        var username = (string?)http.GetRouteValue("xtreamUser") ?? string.Empty;
        var password = (string?)http.GetRouteValue("xtreamPass") ?? string.Empty;

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            logger.LogWarning(
                "Xtream path authentication denied due to missing credentials. path={Path} method={Method} client={Client}",
                routeTemplate,
                methodForLog,
                clientForLog);
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Results.Unauthorized();
        }

        var securityEnabled = LoginAlwaysRequired.For(http) || await endpointSecurityService.IsEnabledAsync(http.RequestAborted);

        ResolvedClientAccess access;

        if (!securityEnabled)
        {
            var profileId = await profileResolver.ResolveActiveProfileIdAsync(null, http.RequestAborted);
            if (string.IsNullOrWhiteSpace(profileId))
                return Results.Problem("No active profile is available for endpoint delivery.", statusCode: StatusCodes.Status503ServiceUnavailable);

            var fallback = new AccessCredential(
                Id: AccessCredential.AnonymousId,
                Username: "anonymous",
                PasswordHash: string.Empty,
                Enabled: true,
                AuthType: AccessCredentialAuthType.UsernamePassword);

            access = new ResolvedClientAccess(
                Credential: fallback,
                Binding: new AccessBinding(fallback.Id, profileId, [profileId], "hdhr-main"),
                Transport: ClientCredentialTransport.None,
                UrlCredential: new AccessUrlCredential(username, password));
        }
        else
        {
            var credential = await credentialValidator.ValidateAsync(username, password, LoginUse.From(http), http.RequestAborted);
            if (credential is null)
            {
                logger.LogWarning(
                    "Xtream path authentication denied due to invalid credentials. path={Path} method={Method} client={Client}",
                    routeTemplate,
                    methodForLog,
                    clientForLog);
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Results.Unauthorized();
            }

            var binding = await endpointSecurityService.GetBindingAsync(credential.Id, http.RequestAborted);
            var activeProfileId = await profileResolver.ResolveActiveProfileIdAsync(binding?.ActiveProfileId, http.RequestAborted);
            if (string.IsNullOrWhiteSpace(activeProfileId))
                return Results.Problem("No active profile is available for endpoint delivery.", statusCode: StatusCodes.Status503ServiceUnavailable);

            access = new ResolvedClientAccess(
                Credential: credential,
                Binding: new AccessBinding(
                    CredentialId: credential.Id,
                    ActiveProfileId: activeProfileId,
                    AllowedProfileIds: [activeProfileId],
                    VirtualTunerId: binding?.VirtualTunerId ?? "hdhr-main"),
                Transport: ClientCredentialTransport.QueryString,
                UrlCredential: new AccessUrlCredential(username, password));
        }

        http.SetResolvedClientAccess(access);
        return await next(context);
    }

    private static string GetRouteTemplate(HttpContext context, string fallback)
        => context.GetEndpoint() is RouteEndpoint routeEndpoint
            ? routeEndpoint.RoutePattern.RawText ?? fallback
            : fallback;
}
