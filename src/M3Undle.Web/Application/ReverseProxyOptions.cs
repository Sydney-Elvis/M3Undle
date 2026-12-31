namespace M3Undle.Web.Application;

public sealed class ReverseProxyOptions
{
    /// <summary>
    /// Individual trusted proxy IP addresses (e.g. "192.168.1.1").
    /// Forwarded headers are only honoured when the connecting IP is in this list,
    /// <see cref="TrustedNetworks"/>, or is a loopback address.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];

    /// <summary>
    /// Trusted proxy CIDR networks (e.g. "10.0.0.0/8").
    /// Forwarded headers are only honoured when the connecting IP belongs to one of
    /// these networks, <see cref="TrustedProxies"/>, or is a loopback address.
    /// </summary>
    public string[] TrustedNetworks { get; set; } = [];

    /// <summary>
    /// Maximum number of entries to process in X-Forwarded-* headers.
    /// Defaults to 1 (only a single directly-connected proxy is trusted).
    /// </summary>
    public int ForwardLimit { get; set; } = 1;

    /// <summary>
    /// Reads the settings. The lists can be arrays, or one comma-separated value as in an environment variable, which
    /// the configuration binder ignores for an array.
    /// </summary>
    public static ReverseProxyOptions Read(IConfiguration section) => new()
    {
        TrustedProxies = ReadList(section.GetSection(nameof(TrustedProxies))),
        TrustedNetworks = ReadList(section.GetSection(nameof(TrustedNetworks))),
        ForwardLimit = section.GetValue(nameof(ForwardLimit), 1),
    };

    private static string[] ReadList(IConfigurationSection section) =>
        [.. section.GetChildren().Select(x => x.Value).Append(section.Value)
            .SelectMany(x => x?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])];
}
