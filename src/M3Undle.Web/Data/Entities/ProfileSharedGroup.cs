namespace M3Undle.Web.Data.Entities;

/// <summary>A shared group used by a profile.</summary>
public sealed class ProfileSharedGroup
{
    public string ProfileId { get; set; } = string.Empty;
    public string SharedGroupId { get; set; } = string.Empty;
    /// <summary>Place among the profile's groups. It never affects channel numbers.</summary>
    public int Position { get; set; }
    /// <summary>When two shared groups want the same number, the one added to the profile first keeps it.</summary>
    public DateTime CreatedUtc { get; set; }

    public Profile Profile { get; set; } = null!;
    public SharedGroup SharedGroup { get; set; } = null!;
}
