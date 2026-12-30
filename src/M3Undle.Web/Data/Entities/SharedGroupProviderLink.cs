namespace M3Undle.Web.Data.Entities;

public sealed class SharedGroupProviderLink
{
    public string SharedGroupId { get; set; } = string.Empty;
    public string ProviderGroupId { get; set; } = string.Empty;
    public DateTime CreatedUtc { get; set; }

    public SharedGroup SharedGroup { get; set; } = null!;
    public ProviderGroup ProviderGroup { get; set; } = null!;
}
