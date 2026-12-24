using System.Text.RegularExpressions;

namespace M3Undle.Web.Application;

/// <summary>How episodes are grouped into the series that Xtream clients see.</summary>
public static partial class XtreamSeriesNaming
{
    public static string Title(string? tvgName, string displayName)
    {
        if (!string.IsNullOrWhiteSpace(tvgName))
            return tvgName.Trim();

        var match = EpisodeMarker().Match(displayName);
        return match.Success ? match.Groups[1].Value.Trim() : displayName;
    }

    public static string Identity(string seriesTitle) => "series:" + seriesTitle;

    [GeneratedRegex(@"^(.*?)\s+[Ss](\d{1,2})[\s\-]*[Ee]?(\d+)")]
    private static partial Regex EpisodeMarker();
}
