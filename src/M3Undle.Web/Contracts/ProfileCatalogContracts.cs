namespace M3Undle.Web.Contracts;

/// <summary>What a profile takes from its providers' movies and series.</summary>
public sealed record ProfileCatalogDto(string MoviesMode, string SeriesMode, List<ProfileCatalogCategoryDto> Categories);

public sealed record ProfileCatalogCategoryDto(
    string ProviderGroupId,
    string ProviderName,
    string Name,
    string ContentType, // 'vod' or 'series'
    int TitleCount,
    bool Picked,
    bool IsNew,      // seen for the first time after the picks were last saved
    bool Available); // false when the provider dropped it or has this kind of content turned off

public sealed class SetProfileCatalogRequest
{
    /// <summary>'all', 'picked' or 'off'.</summary>
    public string MoviesMode { get; set; } = string.Empty;
    public string SeriesMode { get; set; } = string.Empty;

    /// <summary>Every picked category, movies and series together. The others are unpicked.</summary>
    public List<string> ProviderGroupIds { get; set; } = [];
}
