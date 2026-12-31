using M3Undle.Web.Application;
using M3Undle.Web.Observability;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http.HttpResults;

namespace M3Undle.Web.Api;

public static class SiteSettingsApiEndpoints
{
    public static IEndpointRouteBuilder MapSiteSettingsApiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/settings");
        group.RequireAuthorization(UiAccessPolicy.Name);
        group.WithTags("Settings");

        group.MapGet("/endpoint-security", GetEndpointSecurityAsync).WithSummary("Get endpoint security settings");
        group.MapPut("/endpoint-security", UpdateEndpointSecurityAsync).WithSummary("Update endpoint security settings");
        group.MapGet("/ui-access", GetUiAccessAsync).WithSummary("Get whether the web UI and API need a sign-in");
        group.MapPut("/ui-access", UpdateUiAccessAsync).WithSummary("Turn the web UI and API sign-in on or off");
        group.MapGet("/streaming", GetStreamingSettingsAsync).WithSummary("Get streaming settings");
        group.MapPut("/streaming", UpdateStreamingSettingsAsync).WithSummary("Update streaming settings");
        group.MapGet("/generated-hls", GetGeneratedHlsSettingsAsync).WithSummary("Get generated HLS settings");
        group.MapPut("/generated-hls", UpdateGeneratedHlsSettingsAsync).WithSummary("Update generated HLS settings");
        group.MapGet("/refresh-schedule", GetRefreshScheduleAsync).WithSummary("Get refresh schedule settings");
        group.MapPut("/refresh-schedule", UpdateRefreshScheduleAsync).WithSummary("Update refresh schedule settings");
        group.MapGet("/hdhr", GetHdhrSettingsAsync).WithSummary("Get HDHomeRun settings");
        group.MapPut("/hdhr", UpdateHdhrSettingsAsync).WithSummary("Update HDHomeRun settings");
        group.MapGet("/events", GetEventSettingsAsync).WithSummary("Get event settings");
        group.MapPut("/events", UpdateEventSettingsAsync).WithSummary("Update event settings");
        group.MapGet("/observability", GetObservabilitySettingsAsync).WithSummary("Get observability settings");
        group.MapPut("/observability", UpdateObservabilitySettingsAsync).WithSummary("Update observability settings");
        group.MapGet("/observability/tokens", ListMetricsTokensAsync).WithSummary("List metrics tokens");
        group.MapPost("/observability/tokens", CreateMetricsTokenAsync).WithSummary("Create a metrics token");
        group.MapDelete("/observability/tokens/{tokenId}", DeleteMetricsTokenAsync).WithSummary("Delete a metrics token");

        return app;
    }

    private static async Task<Ok<EndpointSecurityResponse>> GetEndpointSecurityAsync(
        IEndpointSecurityService endpointSecurityService,
        CancellationToken cancellationToken)
    {
        var settings = await endpointSecurityService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(new EndpointSecurityResponse(
            Enabled: settings.Enabled,
            Username: settings.Username,
            HasCredential: settings.HasCredential,
            ActiveProfileId: settings.ActiveProfileId,
            VirtualTunerId: settings.VirtualTunerId,
            DefaultMaxStreams: settings.DefaultMaxStreams));
    }

    private static async Task<Results<Ok<EndpointSecurityResponse>, ValidationProblem>> UpdateEndpointSecurityAsync(
        EndpointSecurityUpdateRequest request,
        IEndpointSecurityService endpointSecurityService,
        CancellationToken cancellationToken)
    {
        var result = await endpointSecurityService.UpdateAsync(new UpdateEndpointSecurityCommand(
            Enabled: request.Enabled,
            Username: request.Username,
            Password: request.Password,
            ActiveProfileId: request.ActiveProfileId,
            VirtualTunerId: request.VirtualTunerId,
            XtreamCompatibilityEnabled: request.XtreamCompatibilityEnabled,
            DefaultMaxStreams: request.DefaultMaxStreams,
            ConfirmWithoutLogins: request.ConfirmWithoutLogins), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["endpointSecurity"] = [result.Error ?? "Endpoint security update failed."],
            });
        }

        return TypedResults.Ok(new EndpointSecurityResponse(
            Enabled: result.Settings.Enabled,
            Username: result.Settings.Username,
            HasCredential: result.Settings.HasCredential,
            ActiveProfileId: result.Settings.ActiveProfileId,
            VirtualTunerId: result.Settings.VirtualTunerId,
            DefaultMaxStreams: result.Settings.DefaultMaxStreams));
    }

    private sealed record EndpointSecurityUpdateRequest(
        bool Enabled,
        string? Username,
        string? Password,
        string? ActiveProfileId,
        string? VirtualTunerId,
        bool XtreamCompatibilityEnabled = true,
        int? DefaultMaxStreams = null,
        bool ConfirmWithoutLogins = false);

    private sealed record EndpointSecurityResponse(
        bool Enabled,
        string? Username,
        bool HasCredential,
        string? ActiveProfileId,
        string? VirtualTunerId,
        int DefaultMaxStreams);

    private static async Task<Ok<UiAccessResponse>> GetUiAccessAsync(ISiteSettingsService siteSettings)
        => TypedResults.Ok(new UiAccessResponse(await siteSettings.GetAuthenticationEnabledAsync(), siteSettings.AuthenticationForcedOn));

    private static async Task<Results<Ok<UiAccessResponse>, ValidationProblem>> UpdateUiAccessAsync(
        UiAccessUpdateRequest request,
        ISiteSettingsService siteSettings,
        CancellationToken cancellationToken)
    {
        var error = request.SignInRequired ? null
            : siteSettings.AuthenticationForcedOn ? "M3UNDLE_AUTH_ENABLED=true keeps the sign-in on. Remove it first."
            : !request.ConfirmWithoutSignIn ? "Without a sign-in, anyone who can reach M3Undle can change it. To turn it off anyway, send confirmWithoutSignIn: true."
            : null;
        if (error is not null)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["uiAccess"] = [error] });

        await siteSettings.SetAuthenticationEnabledAsync(request.SignInRequired, cancellationToken);
        return TypedResults.Ok(new UiAccessResponse(await siteSettings.GetAuthenticationEnabledAsync(), siteSettings.AuthenticationForcedOn));
    }

    internal sealed record UiAccessUpdateRequest(bool SignInRequired, bool ConfirmWithoutSignIn = false);

    private sealed record UiAccessResponse(bool SignInRequired, bool ForcedByEnvironment);

    private static async Task<Ok<StreamingSettingsState>> GetStreamingSettingsAsync(
        IStreamingSettingsService streamingSettingsService,
        CancellationToken cancellationToken)
        => TypedResults.Ok(await streamingSettingsService.GetSettingsAsync(cancellationToken));

    private static async Task<Results<Ok<StreamingSettingsState>, ValidationProblem>> UpdateStreamingSettingsAsync(
        StreamingSettingsUpdateRequest request,
        IStreamingSettingsService streamingSettingsService,
        CancellationToken cancellationToken)
    {
        var result = await streamingSettingsService.UpdateAsync(new UpdateStreamingSettingsCommand(
            request.StreamingEnabled,
            request.MaxConcurrentSessions,
            request.IdleGraceSeconds,
            request.IdleGraceHardCapSeconds,
            request.BufferMaxBytesPerSession,
            request.BufferMaxBytesHardCap,
            request.BufferReadChunkSizeBytes,
            request.ReconnectReadStallTimeoutSeconds,
            request.ReconnectOutageWindowSeconds,
            request.ReconnectConnectTimeoutSeconds), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["streaming"] = [result.Error ?? "Streaming settings update failed."],
            });
        }

        return TypedResults.Ok(await streamingSettingsService.GetSettingsAsync(cancellationToken));
    }

    private sealed record StreamingSettingsUpdateRequest(
        bool StreamingEnabled,
        int MaxConcurrentSessions,
        int IdleGraceSeconds,
        int IdleGraceHardCapSeconds,
        int BufferMaxBytesPerSession,
        int BufferMaxBytesHardCap,
        int BufferReadChunkSizeBytes,
        int ReconnectReadStallTimeoutSeconds,
        int ReconnectOutageWindowSeconds,
        int ReconnectConnectTimeoutSeconds);

    private static async Task<Ok<ObservabilitySettingsResponse>> GetObservabilitySettingsAsync(
        IObservabilitySettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var settings = await settingsService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(MapObservabilitySettings(settings));
    }

    private static async Task<Results<Ok<ObservabilitySettingsResponse>, ValidationProblem>> UpdateObservabilitySettingsAsync(
        ObservabilitySettingsUpdateRequest request,
        IObservabilitySettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var result = await settingsService.UpdateAsync(new UpdateObservabilitySettingsCommand(
            request.Enabled,
            request.Mode,
            request.EnableChannelLabels,
            request.LocalAllowedCidrs ?? []), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["observability"] = [result.Error ?? "Observability settings update failed."],
            });
        }

        return TypedResults.Ok(MapObservabilitySettings(result.Settings));
    }

    private static async Task<Ok<IReadOnlyList<MetricsTokenSummary>>> ListMetricsTokensAsync(
        IMetricsTokenService tokenService,
        CancellationToken cancellationToken)
        => TypedResults.Ok(await tokenService.ListAsync(cancellationToken));

    private static async Task<Results<Ok<CreateMetricsTokenResponse>, ValidationProblem>> CreateMetricsTokenAsync(
        CreateMetricsTokenRequest request,
        IMetricsTokenService tokenService,
        CancellationToken cancellationToken)
    {
        var result = await tokenService.CreateAsync(
            new CreateMetricsTokenCommand(request.Name, request.ExpiresUtc), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["metricsToken"] = [result.Error ?? "Metrics token creation failed."],
            });
        }

        return TypedResults.Ok(new CreateMetricsTokenResponse(result.Token!, result.PlainToken!));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteMetricsTokenAsync(
        string tokenId,
        IMetricsTokenService tokenService,
        CancellationToken cancellationToken)
    {
        return await tokenService.DeleteAsync(tokenId, cancellationToken)
            ? TypedResults.NoContent()
            : TypedResults.NotFound();
    }

    private static ObservabilitySettingsResponse MapObservabilitySettings(ObservabilitySettingsSnapshot settings)
        => new(settings.Enabled, settings.Path, settings.Mode, settings.EnableChannelLabels, settings.LocalAllowedCidrs);

    private sealed record ObservabilitySettingsUpdateRequest(
        bool Enabled,
        string Mode,
        bool EnableChannelLabels,
        IReadOnlyList<string>? LocalAllowedCidrs);

    private sealed record ObservabilitySettingsResponse(
        bool Enabled,
        string Path,
        string Mode,
        bool EnableChannelLabels,
        IReadOnlyList<string> LocalAllowedCidrs);

    private sealed record CreateMetricsTokenRequest(string? Name, DateTime? ExpiresUtc);

    private sealed record CreateMetricsTokenResponse(MetricsTokenSummary Token, string PlainToken);

    private static async Task<Ok<GeneratedHlsSettingsResponse>> GetGeneratedHlsSettingsAsync(
        IGeneratedHlsSettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var state = await settingsService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(new GeneratedHlsSettingsResponse(
            Enabled: state.Saved.Enabled,
            FfmpegPath: state.Saved.FfmpegPath,
            FfmpegAvailable: state.FfmpegAvailable,
            FfmpegUnavailableReason: state.FfmpegUnavailableReason,
            EffectivelyEnabled: state.EffectivelyEnabled,
            ConfiguredFfmpegPath: state.ConfiguredFfmpegPath,
            RestartRequired: state.RestartRequired));
    }

    private static async Task<Results<Ok<GeneratedHlsSettingsResponse>, ValidationProblem>> UpdateGeneratedHlsSettingsAsync(
        GeneratedHlsSettingsUpdateRequest request,
        IGeneratedHlsSettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var result = await settingsService.UpdateAsync(new UpdateGeneratedHlsSettingsCommand(
            Enabled: request.Enabled,
            FfmpegPath: request.FfmpegPath), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["generatedHls"] = [result.Error ?? "Generated HLS settings update failed."],
            });
        }

        var state = await settingsService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(new GeneratedHlsSettingsResponse(
            Enabled: state.Saved.Enabled,
            FfmpegPath: state.Saved.FfmpegPath,
            FfmpegAvailable: state.FfmpegAvailable,
            FfmpegUnavailableReason: state.FfmpegUnavailableReason,
            EffectivelyEnabled: state.EffectivelyEnabled,
            ConfiguredFfmpegPath: state.ConfiguredFfmpegPath,
            RestartRequired: state.RestartRequired));
    }

    private sealed record GeneratedHlsSettingsUpdateRequest(
        bool Enabled,
        string? FfmpegPath);

    private sealed record GeneratedHlsSettingsResponse(
        bool Enabled,
        string? FfmpegPath,
        bool FfmpegAvailable,
        string? FfmpegUnavailableReason,
        bool EffectivelyEnabled,
        string ConfiguredFfmpegPath,
        bool RestartRequired);

    // -------------------------------------------------------------------------
    // Refresh schedule
    // -------------------------------------------------------------------------

    private static async Task<Ok<RefreshScheduleResponse>> GetRefreshScheduleAsync(
        IRefreshScheduleService refreshScheduleService,
        CancellationToken cancellationToken)
    {
        var settings = await refreshScheduleService.GetSettingsAsync(cancellationToken);
        var nextRefresh = await refreshScheduleService.GetNextScheduledRefreshUtcAsync(cancellationToken);
        return TypedResults.Ok(new RefreshScheduleResponse(
            ScheduleKind: settings.ScheduleKind,
            StartupCatchup: settings.StartupCatchup,
            NextScheduledRefreshUtc: nextRefresh));
    }

    private static async Task<Results<Ok<RefreshScheduleResponse>, ValidationProblem>> UpdateRefreshScheduleAsync(
        RefreshScheduleUpdateRequest request,
        IRefreshScheduleService refreshScheduleService,
        CancellationToken cancellationToken)
    {
        var (succeeded, error) = await refreshScheduleService.UpdateAsync(
            new RefreshScheduleSettings(request.ScheduleKind, request.StartupCatchup), cancellationToken);

        if (!succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["refreshSchedule"] = [error ?? "Failed to update refresh schedule."],
            });
        }

        var settings = await refreshScheduleService.GetSettingsAsync(cancellationToken);
        var nextRefresh = await refreshScheduleService.GetNextScheduledRefreshUtcAsync(cancellationToken);
        return TypedResults.Ok(new RefreshScheduleResponse(
            ScheduleKind: settings.ScheduleKind,
            StartupCatchup: settings.StartupCatchup,
            NextScheduledRefreshUtc: nextRefresh));
    }

    private sealed record RefreshScheduleUpdateRequest(string ScheduleKind, bool StartupCatchup);
    private sealed record RefreshScheduleResponse(string ScheduleKind, bool StartupCatchup, DateTime? NextScheduledRefreshUtc);

    // -------------------------------------------------------------------------
    // HDHomeRun settings
    // -------------------------------------------------------------------------

    private static async Task<Ok<HdhrSettingsResponse>> GetHdhrSettingsAsync(
        IHdHomeRunSettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var state = await settingsService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(MapHdhrResponse(state));
    }

    private static async Task<Results<Ok<HdhrSettingsResponse>, ValidationProblem>> UpdateHdhrSettingsAsync(
        HdhrSettingsUpdateRequest request,
        IHdHomeRunSettingsService settingsService,
        CancellationToken cancellationToken)
    {
        var result = await settingsService.UpdateAsync(new UpdateHdhrSettingsCommand(
            Enabled: request.Enabled,
            TunerCountOverride: request.TunerCountOverride,
            FriendlyName: request.FriendlyName,
            AdvertisedBaseUrl: request.AdvertisedBaseUrl,
            DiscoveryEnabled: request.DiscoveryEnabled,
            SsdpEnabled: request.SsdpEnabled,
            SiliconDustDiscoveryEnabled: request.SiliconDustDiscoveryEnabled,
            AllowedNetworks: request.AllowedNetworks,
            PasswordRequired: request.PasswordRequired), cancellationToken);

        if (!result.Succeeded)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["hdhr"] = [result.Error ?? "HDHR settings update failed."],
            });
        }

        var state = await settingsService.GetSettingsAsync(cancellationToken);
        return TypedResults.Ok(MapHdhrResponse(state));
    }

    private static HdhrSettingsResponse MapHdhrResponse(HdhrSettingsState state) =>
        new(
            Enabled: state.Saved.Enabled,
            EffectiveTunerCount: state.Saved.EffectiveTunerCount,
            TunerCountOverride: state.Saved.TunerCountOverride,
            ProviderTunerLimit: state.Saved.ProviderTunerLimit,
            IsStreamLimitEnforced: state.Saved.IsStreamLimitEnforced,
            FriendlyName: state.Saved.FriendlyName,
            ResolvedFriendlyName: state.Saved.ResolvedFriendlyName,
            AdvertisedBaseUrl: state.Saved.AdvertisedBaseUrl,
            ResolvedBaseUrl: state.Saved.ResolvedBaseUrl,
            DiscoveryEnabled: state.Saved.DiscoveryEnabled,
            SsdpEnabled: state.Saved.SsdpEnabled,
            SiliconDustDiscoveryEnabled: state.Saved.SiliconDustDiscoveryEnabled,
            RestartRequired: state.RestartRequired,
            DisabledByEnvironment: state.DisabledByEnvironment,
            AllowedNetworks: state.Saved.AllowedNetworks,
            PasswordRequired: state.Saved.PasswordRequired);

    private sealed record HdhrSettingsUpdateRequest(
        bool Enabled,
        int? TunerCountOverride,
        string? FriendlyName,
        string? AdvertisedBaseUrl,
        bool DiscoveryEnabled,
        bool SsdpEnabled,
        bool SiliconDustDiscoveryEnabled,
        string? AllowedNetworks = null,
        bool? PasswordRequired = null);

    private static async Task<Ok<EventSettingsResponse>> GetEventSettingsAsync(
        IEventService eventService,
        CancellationToken cancellationToken)
    {
        var days = await eventService.GetRetentionDaysAsync(cancellationToken);
        return TypedResults.Ok(new EventSettingsResponse(days));
    }

    private static async Task<Results<Ok<EventSettingsResponse>, BadRequest<string>>> UpdateEventSettingsAsync(
        EventSettingsRequest request,
        IEventService eventService,
        CancellationToken cancellationToken)
    {
        if (request.RetentionDays is < SystemEventSettings.MinRetentionDays or > SystemEventSettings.MaxRetentionDays)
            return TypedResults.BadRequest(
                $"Event retention days must be between {SystemEventSettings.MinRetentionDays} and {SystemEventSettings.MaxRetentionDays}.");
        await eventService.SetRetentionDaysAsync(request.RetentionDays, cancellationToken);
        return TypedResults.Ok(new EventSettingsResponse(request.RetentionDays));
    }

    private sealed record EventSettingsResponse(int RetentionDays);
    private sealed record EventSettingsRequest(int RetentionDays);

    private sealed record HdhrSettingsResponse(
        bool Enabled,
        int EffectiveTunerCount,
        int? TunerCountOverride,
        int? ProviderTunerLimit,
        bool IsStreamLimitEnforced,
        string? FriendlyName,
        string ResolvedFriendlyName,
        string? AdvertisedBaseUrl,
        string ResolvedBaseUrl,
        bool DiscoveryEnabled,
        bool SsdpEnabled,
        bool SiliconDustDiscoveryEnabled,
        bool RestartRequired,
        bool DisabledByEnvironment,
        string? AllowedNetworks,
        bool PasswordRequired);
}
