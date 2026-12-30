namespace M3Undle.Web.Data.Entities;

public sealed class SharedGroupChannel
{
    public string SharedGroupChannelId { get; set; } = string.Empty;
    public string SharedGroupId { get; set; } = string.Empty;
    /// <summary>The provider channel this entry was added as. It names the published channel even when a backup plays.</summary>
    public string ProviderChannelId { get; set; } = string.Empty;
    public string State { get; set; } = "included"; // pending | included | excluded
    /// <summary>Place in the group. Null sorts after the placed channels, by number and then name.</summary>
    public int? Position { get; set; }
    public int? ChannelNumber { get; set; }
    public string? DisplayNameOverride { get; set; }
    public string? TvgIdOverride { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    public SharedGroup SharedGroup { get; set; } = null!;
    public ProviderChannel ProviderChannel { get; set; } = null!;
    public ICollection<SharedGroupChannelSource> Sources { get; set; } = new List<SharedGroupChannelSource>();
}
