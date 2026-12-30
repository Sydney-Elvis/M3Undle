using M3Undle.Web.Contracts.Providers;

namespace M3Undle.Web.Components.ProviderForms;

public sealed record XtreamPrefill(
    string Name,
    string BaseUrl,
    string Username,
    string Password,
    bool IncludeXmltv,
    bool Enabled = true,
    int TimeoutSeconds = 120,
    bool LimitConcurrentStreams = false,
    int ConcurrentStreamLimit = 1,
    bool IncludeVod = true,
    bool IncludeSeries = true,
    bool ForceMpegTs = false,
    string CleanRelayMode = "auto",
    string ProfileId = "");

public sealed record UrlProviderPrefill(
    string Name,
    string Url,
    string? XmltvUrl);

public enum UrlProviderMode { Url, File }

internal static class SharedProfileText
{
    /// <summary>Explains what choosing a profile that already has a provider does; null when none has.</summary>
    public static string? For(
        IEnumerable<string> profileIds, IEnumerable<ProfileListItemDto> profiles, IEnumerable<ProviderDto> otherProviders)
    {
        var shared = profiles
            .Where(p => profileIds.Contains(p.ProfileId))
            .Select(p => (p.Name, Providers: otherProviders.Where(x => x.AssociatedProfileIds.Contains(p.ProfileId)).Select(x => x.Name).ToList()))
            .Where(x => x.Providers.Count > 0)
            .Select(x => $"{x.Name} also uses {string.Join(", ", x.Providers)}.")
            .ToList();

        return shared.Count == 0 ? null : string.Join(" ", shared) + " Their channels are published as one lineup.";
    }
}
