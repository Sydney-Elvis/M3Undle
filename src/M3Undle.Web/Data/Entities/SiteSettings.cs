namespace M3Undle.Web.Data.Entities;

public sealed class SiteSettings
{
    public int Id { get; set; }

    /// <summary>The web UI and API need a sign-in. Off only when an administrator chose that.</summary>
    public bool AuthenticationEnabled { get; set; } = true;

    /// <summary>Playback needs a login. Off only when an administrator chose that.</summary>
    public bool EndpointSecurityEnabled { get; set; } = true;
    public bool StreamingEnabled { get; set; } = true;
    public int StreamMaxConcurrentSessions { get; set; } = 50;
    public int StreamIdleGraceSeconds { get; set; } = 15;
    public int StreamIdleGraceHardCapSeconds { get; set; } = 120;
    public int StreamBufferMaxBytesPerSession { get; set; } = 4 * 1024 * 1024;
    public int StreamBufferMaxBytesHardCap { get; set; } = 32 * 1024 * 1024;
    public int StreamBufferReadChunkSizeBytes { get; set; } = 32 * 1024;
    public int StreamReconnectReadStallTimeoutSeconds { get; set; } = 30;
    public int StreamReconnectOutageWindowSeconds { get; set; } = 75;
    public int StreamReconnectConnectTimeoutSeconds { get; set; } = 15;
    public bool StreamingSettingsRestartRequired { get; set; }
    public bool HdhrEnabled { get; set; } = true;
    public int? HdhrTunerCountOverride { get; set; }
    public string? HdhrAdvertisedBaseUrl { get; set; }
    public bool HdhrDiscoveryEnabled { get; set; } = true;
    public bool HdhrSsdpEnabled { get; set; } = true;
    public bool HdhrSiliconDustDiscoveryEnabled { get; set; } = true;
    public string? HdhrFriendlyName { get; set; }
    public bool HdhrSettingsRestartRequired { get; set; }
    public bool GeneratedHlsEnabled { get; set; } = true;
    public string? GeneratedHlsFfmpegPath { get; set; }
    public bool GeneratedHlsSettingsRestartRequired { get; set; }

    // Refresh schedule — "manual" | "6h" | "12h" | "24h"
    public string RefreshScheduleKind { get; set; } = "6h";
    public bool RefreshStartupCatchup { get; set; } = true;

    public int EventRetentionDays { get; set; } = 7;

    public bool ObservabilityMetricsEnabled { get; set; } = true;
    public string ObservabilityMetricsMode { get; set; } = "LocalOnly";
    public bool ObservabilityMetricsEnableChannelLabels { get; set; }
    public string? ObservabilityMetricsLocalAllowedCidrs { get; set; }

    public bool XtreamCompatibilityEnabled { get; set; } = true;

    /// <summary>Streams at the same time for a login without its own limit. 0 is unlimited.</summary>
    public int LoginMaxStreams { get; set; }
    public string? HdhrAllowedNetworks { get; set; }

    /// <summary>HDHomeRun needs a login too, while playback does. When off, only the allowed networks can connect.</summary>
    public bool HdhrPasswordRequired { get; set; } = true;

    // Portable backup schedule — disabled by default until an operator opts in (see
    // .ai_docs/M3Undle_Backup_Restore_Implementation_Plan.md §6). Fixed weekly cadence only.
    public bool BackupScheduleEnabled { get; set; }
    public DateTime? BackupLastRunUtc { get; set; }
}
