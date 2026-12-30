namespace M3Undle.Web.Data.Entities;

/// <summary>A group of channels built once and used by any number of profiles.</summary>
public sealed class SharedGroup
{
    /// <summary>
    /// Also the custom group ID in a published channel's placement key, so a custom group saved as a
    /// shared one keeps its stream keys.
    /// </summary>
    public string SharedGroupId { get; set; } = string.Empty;
    /// <summary>Unique, and only shown in M3Undle.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>What viewers see. Several groups can have the same one.</summary>
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>What happens to new channels in the linked provider groups: select (wait for review) or all.</summary>
    public string ChannelMode { get; set; } = "select";
    public string TrackingPolicy { get; set; } = "review";
    public string? TrackingKeywords { get; set; }
    public int? AutoNumStart { get; set; }
    public int? AutoNumEnd { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }

    public ICollection<SharedGroupChannel> Channels { get; set; } = new List<SharedGroupChannel>();
    public ICollection<SharedGroupProviderLink> ProviderLinks { get; set; } = new List<SharedGroupProviderLink>();
    public ICollection<ProfileSharedGroup> Profiles { get; set; } = new List<ProfileSharedGroup>();
}
