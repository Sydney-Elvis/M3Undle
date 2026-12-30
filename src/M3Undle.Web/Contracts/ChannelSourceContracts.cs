namespace M3Undle.Web.Contracts;

public sealed class PublishedChannelDto
{
    public string ChannelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public int? ChannelNumber { get; set; }
    public string? GroupName { get; set; }
    public int BackupCount { get; set; }
}

public sealed class ChannelSourcesDto
{
    public string ChannelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>In the order they are tried. The first is the primary; the rest are backups.</summary>
    public List<ChannelSourceDto> Sources { get; set; } = [];
}

public sealed class ChannelSourceDto
{
    public string ProviderChannelId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? GroupName { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string ProviderName { get; set; } = string.Empty;
    /// <summary>False while the source is skipped: its provider is disabled or unlinked, or no longer lists it.</summary>
    public bool Available { get; set; }

    /// <summary>Names a position in the ordered sources: "Primary", "1st backup", "2nd backup" and so on.</summary>
    public static string RankName(int index) => index switch
    {
        0 => "Primary",
        1 => "1st backup",
        2 => "2nd backup",
        3 => "3rd backup",
        _ => $"{index}th backup",
    };
}

public sealed class SetChannelSourcesRequest
{
    /// <summary>Every source, in the order to try them. One entry means the channel has no backup.</summary>
    public List<string> ProviderChannelIds { get; set; } = [];
}
