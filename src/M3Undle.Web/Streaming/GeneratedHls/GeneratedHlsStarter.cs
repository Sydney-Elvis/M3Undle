using M3Undle.Web.Security;
using M3Undle.Web.Streaming.Models;
using M3Undle.Web.Streaming.Resolution;
using M3Undle.Web.Streaming.Sessions;

namespace M3Undle.Web.Streaming.GeneratedHls;

/// <summary>Opens a generated HLS session for a resolved channel, reading through its shared session.</summary>
public static class GeneratedHlsStarter
{
    /// <summary>Marks a relay request whose reader is moved to a backup when the source fails.</summary>
    public const string HasBackupsQuery = "backups";

    /// <summary>
    /// Returns null when HLS could not be started. When every source of a channel with backups failed,
    /// Retry-After is already set on the response.
    /// </summary>
    public static async Task<GeneratedHlsSessionHandle?> StartAsync(
        HttpContext context,
        StreamResolveResult resolved,
        bool useSharedSession,
        ChannelSessionManager channelSessionManager,
        GeneratedHlsSessionManager generatedHlsSessionManager,
        string requestedRoute,
        CancellationToken ct,
        bool upgradedFromTs = false)
    {
        var source = resolved.SourceDescriptor!;
        ChannelStreamSession? parentSession;
        HlsSource? started = null;

        if (resolved.Candidates is { } candidates)
        {
            if (!generatedHlsSessionManager.IsEffectivelyEnabled)
                return null;

            try
            {
                started = await channelSessionManager.StartForGeneratedHlsAsync(candidates, ct);
            }
            catch (StreamAdmissionException ex)
            {
                // No direct connection here: that would bypass the provider limit or cooldown that refused it.
                if (ex.RetryAfterSeconds is { } retryAfter)
                    context.Response.Headers.RetryAfter = retryAfter.ToString();
                return null;
            }

            source = started.Source;
            parentSession = started.Session;
        }
        else
        {
            parentSession = await channelSessionManager.TryGetOrCreateForGeneratedHlsAsync(source, useSharedSession, ct);
        }

        using (started)
        {
            var streamUrl = source.StreamUrl;
            string? relaySecret = null;
            Func<ChannelSessionKey, string>? relayUrl = null;
            if (parentSession is not null)
            {
                var port = context.RequestServices.GetRequiredService<PlaybackPort>().InternalPort(context);
                var query = resolved.Candidates is null ? "" : $"?{HasBackupsQuery}=true";
                relayUrl = key =>
                    $"http://127.0.0.1:{port}/internal/relay/{Uri.EscapeDataString(key.ProviderId)}/{Uri.EscapeDataString(key.ProviderChannelId)}.ts{query}";
                streamUrl = relayUrl(source.SessionKey);
                relaySecret = context.RequestServices.GetRequiredService<InternalRelaySecretService>().Secret;
            }

            return await generatedHlsSessionManager.CreateSessionAsync(
                new GeneratedHlsSessionRequest(
                    StreamUrl: streamUrl,
                    DisplayName: source.DisplayName,
                    ProviderId: relaySecret is null ? source.ProviderId : null,
                    AdmissionKey: source.SessionKey,
                    InternalRelaySecret: relaySecret,
                    ParentStreamSessionId: parentSession?.SessionId,
                    RequestedRoute: requestedRoute,
                    UpgradedFromTs: upgradedFromTs,
                    Candidates: resolved.Candidates,
                    RelayUrl: relayUrl),
                ct);
        }
    }
}
