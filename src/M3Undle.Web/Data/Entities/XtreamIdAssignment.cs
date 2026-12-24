namespace M3Undle.Web.Data.Entities;

/// <summary>A numeric Xtream ID kept because more than one published item wants the same one.</summary>
public sealed class XtreamIdAssignment
{
    public string ProfileId { get; set; } = string.Empty;
    /// <summary><c>stream</c> or <c>series</c>.</summary>
    public string Kind { get; set; } = string.Empty;
    public int NumericId { get; set; }
    public string Identity { get; set; } = string.Empty;

    public Profile Profile { get; set; } = null!;
}
