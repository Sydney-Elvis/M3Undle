using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http;

namespace M3Undle.Web.Api;

internal static class StreamErrorResponse
{
    internal static async Task WriteHtmlErrorAsync(
        HttpResponse response,
        int statusCode,
        string message,
        CancellationToken cancellationToken = default)
    {
        response.StatusCode = statusCode;
        response.ContentType = "text/html; charset=utf-8";
        response.Headers.CacheControl = "no-cache, no-store";

        var html = $$$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>Stream Unavailable</title>
            <style>
            body{font-family:system-ui,sans-serif;display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0;background:#111;color:#e0e0e0}
            .card{text-align:center;max-width:480px;padding:2rem}
            h1{font-size:1.4rem;margin:0 0 .5rem}
            p{color:#999;margin:0}
            </style>
            </head>
            <body><div class="card"><h1>Stream Unavailable</h1><p>{{{HtmlEncode(message)}}}</p></div></body>
            </html>
            """;

        await response.WriteAsync(html, cancellationToken);
    }

    /// <summary>Refuses a new stream because its login already plays as many as it may.</summary>
    internal static Task WriteStreamLimitAsync(HttpContext context, ILogger logger, string title, CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "Stream refused: login {Login} is at its limit of {Limit}. channel={Channel} client={Client}",
            context.GetLogin()?.Name,
            context.GetResolvedClientAccess().Credential.MaxStreams,
            title,
            context.Connection.RemoteIpAddress);
        return WriteStreamLimitAsync(context, cancellationToken);
    }

    internal static Task WriteStreamLimitAsync(HttpContext context, CancellationToken cancellationToken)
    {
        // HDHomeRun clients know "all tuners in use", and nothing else that fits.
        var hdHomeRun = LoginUse.From(context).Endpoint == LoginUse.HdHomeRun;
        if (hdHomeRun)
            context.Response.Headers["X-HDHomeRun-Error"] = "805";
        context.Response.StatusCode = hdHomeRun ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = "15";
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync("This login is already playing on as many devices as it may.", cancellationToken);
    }

    private static string HtmlEncode(string value)
        => System.Net.WebUtility.HtmlEncode(value);
}
