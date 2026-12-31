namespace M3Undle.Web.Data.Entities;

public sealed class EndpointCredential
{
    public string EndpointCredentialId { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string Username { get; set; } = string.Empty;
    public string NormalizedUsername { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string AuthType { get; set; } = "password";
    public DateTime? LastUsedUtc { get; set; }
    public string? LastEndpoint { get; set; }
    public string? LastAddress { get; set; }
    public string? LastUserAgent { get; set; }

    /// <summary>Streams at the same time. Null follows <see cref="SiteSettings.LoginMaxStreams"/>, 0 is unlimited.</summary>
    public int? MaxStreams { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    public ICollection<EndpointAccessBinding> Bindings { get; set; } = new List<EndpointAccessBinding>();
}
