using M3Undle.Web.Security;

namespace M3Undle.Web.Contracts;

/// <summary>What a TV or app signs in with. It decides which profile the device gets.</summary>
public sealed record LoginDto(
    string LoginId,
    string Name,
    string Username,
    string? ProfileId, // null only for a login from an earlier version, which follows the active profile
    string? ProfileName,
    bool ProfileEnabled,
    bool Enabled,
    DateTime? LastUsedUtc,
    DateTime CreatedUtc,
    int? MaxStreams,  // null follows the default, 0 is unlimited
    int StreamLimit,  // what applies; 0 is unlimited
    string? LastEndpoint,
    string? LastAddress,
    string? LastUserAgent,
    IReadOnlyList<LoginStream> ActiveStreams,
    LoginRefusal? LastRefusal); // since M3Undle started

public sealed class SaveLoginRequest
{
    /// <summary>Who or what uses the login. The username when empty.</summary>
    public string? Name { get; set; }
    public string Username { get; set; } = string.Empty;

    /// <summary>Required for a new login. Null or empty keeps the current one.</summary>
    public string? Password { get; set; }
    public string? ProfileId { get; set; }
    public bool Enabled { get; set; } = true;

    /// <summary>Streams at the same time. Null follows the default, 0 is unlimited.</summary>
    public int? MaxStreams { get; set; }
}
