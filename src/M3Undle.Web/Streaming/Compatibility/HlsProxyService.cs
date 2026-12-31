using M3Undle.Core.Net;
using System.Security.Cryptography;
using System.Text;
using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Streaming.Relay;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace M3Undle.Web.Streaming.Compatibility;

/// <summary>
/// Fetches HLS manifests from upstream providers, rewrites segment URIs to go through
/// M3Undle's segment proxy, and proxies raw segment bytes to clients.
/// </summary>
public sealed class HlsProxyService(
    IHttpClientFactory httpClientFactory,
    IServiceScopeFactory scopeFactory,
    HlsManifestRewriter manifestRewriter,
    ILogger<HlsProxyService> logger)
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// True when this address came from a manifest that was rewritten here. Without this check a client could make the
    /// server fetch any address, including ones on the home network.
    /// </summary>
    public bool IsIssued(string upstreamUrl, string? signature)
        => signature is not null
           && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(upstreamUrl)), Encoding.UTF8.GetBytes(signature));

    private string Sign(string upstreamUrl)
        => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(upstreamUrl)));

    /// <summary>
    /// Tries each URL in <paramref name="candidates"/> in order, fetching and rewriting the first
    /// that returns a valid M3U8 manifest.  Returns null if all candidates fail.
    /// </summary>
    public async Task<string?> FetchAndRewriteManifestAsync(
        IReadOnlyList<string> candidates,
        StreamSourceDescriptor sourceDescriptor,
        string segmentProxyBaseUrl,
        CancellationToken ct)
    {
        using var client = httpClientFactory.CreateClient("stream-relay");
        await ApplyProviderHeadersAsync(client, sourceDescriptor.ProviderId, ct);

        foreach (var upstreamUrl in candidates)
        {
            var result = await TryFetchManifestAsync(client, upstreamUrl, sourceDescriptor, segmentProxyBaseUrl, ct);
            if (result is not null)
                return result;
        }

        return null;
    }

    private async Task<string?> TryFetchManifestAsync(
        HttpClient client,
        string upstreamM3u8Url,
        StreamSourceDescriptor sourceDescriptor,
        string segmentProxyBaseUrl,
        CancellationToken ct)
    {
        try
        {
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(TimeSpan.FromSeconds(10));

            using var response = await client.GetAsync(
                upstreamM3u8Url,
                HttpCompletionOption.ResponseHeadersRead,
                fetchCts.Token);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "HLS manifest fetch returned {Status} for '{Channel}' — upstream: {Url}",
                    (int)response.StatusCode,
                    sourceDescriptor.DisplayName,
                    UrlRedactor.RedactToOrigin(upstreamM3u8Url));
                return null;
            }

            var content = await response.Content.ReadAsStringAsync(ct);
            if (!content.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "Upstream response for '{Channel}' is not an M3U8 manifest (no #EXTM3U header).",
                    sourceDescriptor.DisplayName);
                return null;
            }

            logger.LogInformation(
                "HLS manifest fetched for '{Channel}' via {Url}",
                sourceDescriptor.DisplayName,
                UrlRedactor.RedactToOrigin(upstreamM3u8Url));

            var manifestUri = response.RequestMessage?.RequestUri ?? new Uri(upstreamM3u8Url);
            return manifestRewriter.Rewrite(content, manifestUri, segUri =>
                BuildProxyUrl(segmentProxyBaseUrl, segUri.ToString()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("HLS manifest fetch timed out for '{Channel}' — {Url}",
                sourceDescriptor.DisplayName, UrlRedactor.RedactToOrigin(upstreamM3u8Url));
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "HLS manifest fetch failed for '{Channel}' — {Url}",
                sourceDescriptor.DisplayName, UrlRedactor.RedactToOrigin(upstreamM3u8Url));
            return null;
        }
    }

    /// <summary>
    /// Writes the provider's response as a rewritten playlist when it is one. Returns false, with nothing written, when it
    /// is any other file.
    /// </summary>
    public async Task<bool> TryServePlaylistAsync(
        HttpContext context,
        HttpClient client,
        HttpResponseMessage upstreamResponse,
        string segmentProxyBaseUrl,
        CancellationToken ct)
    {
        var contentType = upstreamResponse.Content.Headers.ContentType?.MediaType;
        var url = upstreamResponse.RequestMessage?.RequestUri;
        if (!upstreamResponse.IsSuccessStatusCode || url is null)
            return false;
        // A provider can also serve the video itself from an address that ends in .m3u8.
        if (!HlsDetection.IsHlsContentType(contentType)
            && (!url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                || contentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true))
            return false;

        // A player may ask for part of the file. A playlist is only useful whole.
        using var whole = upstreamResponse.StatusCode == System.Net.HttpStatusCode.PartialContent
            ? await client.GetAsync(url, ct)
            : null;
        if (whole is { IsSuccessStatusCode: false })
            return false;

        var content = await (whole ?? upstreamResponse).Content.ReadAsStringAsync(ct);
        if (!content.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            // The body has been read, so it can no longer be passed through.
            logger.LogWarning("Provider sent an HLS content type without a playlist — {Url}", UrlRedactor.RedactToOrigin(url.ToString()));
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            return true;
        }

        var rewritten = manifestRewriter.Rewrite(content, url, x => BuildProxyUrl(segmentProxyBaseUrl, x.ToString()));
        context.Response.ContentType = "application/vnd.apple.mpegurl";
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.WriteAsync(rewritten, ct);
        return true;
    }

    /// <summary>
    /// Proxies a single upstream URL (segment or sub-manifest) to the client response.
    /// If the upstream returns an M3U8, it is rewritten before forwarding.
    /// When <paramref name="providerId"/> is supplied the same provider-specific headers
    /// (User-Agent, custom headers) that are applied during manifest fetch are also applied
    /// here, so segment/sub-manifest requests succeed for providers that require them.
    /// </summary>
    public async Task ProxyAsync(
        HttpContext context,
        string upstreamUrl,
        string segmentProxyBaseUrl,
        string? providerId,
        CancellationToken ct,
        Action<long>? reportRelayedBytes = null)
    {
        using var client = httpClientFactory.CreateClient("stream-relay");
        await ApplyProviderHeadersAsync(client, providerId, ct);

        try
        {
            // An HLS movie can be one file, with each segment a part of it.
            using var request = new HttpRequestMessage(HttpMethod.Get, upstreamUrl);
            DirectRelayHttpHeaders.ApplyRequestHeaders(context.Request, request);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (!response.IsSuccessStatusCode)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                return;
            }

            var contentType = response.Content.Headers.ContentType?.ToString();

            // Sub-manifest (e.g. variant playlist or media playlist from master) — rewrite it too
            if (HlsDetection.IsHlsContentType(contentType)
                || upstreamUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var content = await response.Content.ReadAsStringAsync(ct);
                if (content.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
                {
                    var manifestUri = response.RequestMessage?.RequestUri ?? new Uri(upstreamUrl);
                    var rewritten = manifestRewriter.Rewrite(content, manifestUri, segUri =>
                        BuildProxyUrl(segmentProxyBaseUrl, segUri.ToString()));

                    context.Response.ContentType = "application/vnd.apple.mpegurl";
                    context.Response.Headers.CacheControl = "no-cache";
                    await context.Response.WriteAsync(rewritten, ct);
                    return;
                }
            }

            // Raw segment — stream bytes through unchanged
            DirectRelayHttpHeaders.ApplyResponseHeaders(context.Response, response);

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            if (reportRelayedBytes is null)
            {
                await stream.CopyToAsync(context.Response.Body, ct);
            }
            else
            {
                long total = 0;
                try
                {
                    await RelayByteCopier.CopyWithByteReportingAsync(
                        stream, context.Response.Body, t => total = t, ct);
                }
                finally
                {
                    reportRelayedBytes(total);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Client disconnected — normal
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "HLS segment proxy request failed for {Url}", UrlRedactor.RedactToOrigin(upstreamUrl));
            if (!context.Response.HasStarted)
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    private string BuildProxyUrl(string segmentProxyBaseUrl, string upstreamUri)
    {
        var encoded = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(upstreamUri));
        return QueryHelpers.AddQueryString(segmentProxyBaseUrl, new Dictionary<string, string?> { ["u"] = encoded, ["s"] = Sign(upstreamUri) });
    }

    private async Task ApplyProviderHeadersAsync(HttpClient client, string? providerId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerId))
            return;

        var (userAgent, headersJson) = await GetProviderMetaAsync(providerId, ct);
        if (!string.IsNullOrWhiteSpace(userAgent))
            client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        if (!string.IsNullOrWhiteSpace(headersJson))
            ProviderFetcher.ApplyHeadersFromJson(client, headersJson);
    }

    private async Task<(string? UserAgent, string? HeadersJson)> GetProviderMetaAsync(
        string providerId,
        CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        var provider = await db.Providers
            .AsNoTracking()
            .Where(x => x.ProviderId == providerId && x.Enabled)
            .Select(x => new { x.UserAgent, x.HeadersJson })
            .FirstOrDefaultAsync(ct);

        return provider is null ? (null, null) : (provider.UserAgent, provider.HeadersJson);
    }
}
