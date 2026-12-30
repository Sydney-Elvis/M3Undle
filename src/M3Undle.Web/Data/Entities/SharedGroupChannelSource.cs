namespace M3Undle.Web.Data.Entities;

/// <summary>
/// One of the provider channels a shared group's channel can play from, tried in <see cref="Priority"/>
/// order. A channel without backups has none of these.
/// </summary>
public sealed class SharedGroupChannelSource
{
    public string SharedGroupChannelId { get; set; } = string.Empty;
    public string ProviderChannelId { get; set; } = string.Empty;
    public int Priority { get; set; }

    public SharedGroupChannel Channel { get; set; } = null!;
    public ProviderChannel ProviderChannel { get; set; } = null!;
}
