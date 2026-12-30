namespace M3Undle.Web.Contracts;

public sealed class SharedGroupDto
{
    public string SharedGroupId { get; set; } = string.Empty;
    /// <summary>Unique, and only shown in M3Undle.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>What viewers see. Several groups can have the same one.</summary>
    public string DisplayName { get; set; } = string.Empty;
    public string ChannelMode { get; set; } = string.Empty;
    public string TrackingPolicy { get; set; } = string.Empty;
    public string? TrackingKeywords { get; set; }
    public int? AutoNumStart { get; set; }
    public int? AutoNumEnd { get; set; }
    public int ChannelCount { get; set; }
    /// <summary>Channels a linked provider group offers that nobody has added or dismissed yet.</summary>
    public int PendingCount { get; set; }
    public List<SharedGroupUseDto> Profiles { get; set; } = [];
}

public sealed class SharedGroupUseDto
{
    public string ProfileId { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    /// <summary>Channels left out because the profile uses none of the providers they come from.</summary>
    public int LeftOutCount { get; set; }
}

public sealed class CreateSharedGroupRequest
{
    public string Name { get; set; } = string.Empty;
    /// <summary>The name itself when left empty.</summary>
    public string? DisplayName { get; set; }
}

/// <summary>Replaces every setting of the group.</summary>
public sealed class UpdateSharedGroupRequest
{
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string ChannelMode { get; set; } = "select";
    public string TrackingPolicy { get; set; } = "review";
    public string? TrackingKeywords { get; set; }
    public int? AutoNumStart { get; set; }
    public int? AutoNumEnd { get; set; }
}

public sealed class SharedGroupChannelDto
{
    public string SharedGroupChannelId { get; set; } = string.Empty;
    public string ProviderChannelId { get; set; } = string.Empty;
    /// <summary>The provider's name for the channel.</summary>
    public string ProviderDisplayName { get; set; } = string.Empty;
    public string? DisplayNameOverride { get; set; }
    public string DisplayName => DisplayNameOverride ?? ProviderDisplayName;
    public string? TvgIdOverride { get; set; }
    public int? ChannelNumber { get; set; }
    public string State { get; set; } = string.Empty;
    public string? GroupName { get; set; }
    public string ProviderName { get; set; } = string.Empty;
    /// <summary>False while its provider is disabled or no longer lists it.</summary>
    public bool Available { get; set; }
    /// <summary>What it plays from, in the order tried; empty when it has no backups.</summary>
    public List<ChannelSourceDto> Sources { get; set; } = [];
}

/// <summary>Replaces the channel's number, name and guide ID.</summary>
public sealed class UpdateSharedGroupChannelRequest
{
    public int? ChannelNumber { get; set; }
    public string? DisplayName { get; set; }
    public string? TvgId { get; set; }
}

public sealed class SharedGroupChannelIdsRequest
{
    public List<string> ChannelIds { get; set; } = [];
}

public sealed class SharedGroupLinkDto
{
    public string ProviderGroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    public int ChannelCount { get; set; }
}

public sealed class SaveAsSharedGroupRequest
{
    /// <summary>Set for a custom group; otherwise <see cref="GroupName"/> names a mapped group.</summary>
    public string? CustomGroupId { get; set; }
    /// <summary>The mapped group's name as viewers see it.</summary>
    public string? GroupName { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Use the shared group in this profile in place of the original.</summary>
    public bool Replace { get; set; }
}

public sealed class ProfileGroupsDto
{
    /// <summary>In the order viewers see them.</summary>
    public List<ProfileGroupDto> Groups { get; set; } = [];
    public List<SharedGroupChoiceDto> SharedGroups { get; set; } = [];
    /// <summary>The shared groups in use, in the order they joined the profile.</summary>
    public List<string> UsedSince { get; set; } = [];
    /// <summary>The numbers this profile's own mapping uses, and by what.</summary>
    public Dictionary<int, string> OwnNumbers { get; set; } = [];
}

/// <summary>A group in a profile: a shared one, or everything the profile's own mapping lists under a name.</summary>
public sealed record ProfileGroupDto(string DisplayName, string? SharedGroupId)
{
    public int ChannelCount { get; init; }
}

public sealed class SharedGroupChoiceDto
{
    public string SharedGroupId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>Channels this profile's providers can play.</summary>
    public int ChannelCount { get; set; }
    public int LeftOutCount { get; set; }
    /// <summary>The numbers set on its channels, and for which.</summary>
    public Dictionary<int, string> Numbers { get; set; } = [];
}

public sealed class SetProfileGroupsRequest
{
    /// <summary>Every group in order. A shared group that is not listed leaves the profile.</summary>
    public List<ProfileGroupDto> Groups { get; set; } = [];
}
