namespace M3Undle.Core.Net;

/// <summary>
/// Redacts sensitive information from URLs for safe logging and display.
/// </summary>
public static class UrlRedactor
{
    private const string Mask = "***";

    // Xtream panels put the login in the path: /live/{user}/{pass}/{id}.ts, /playlist/{user}/{pass}/m3u_plus, ...
    private static readonly HashSet<string> CredentialPathPrefixes =
        new(StringComparer.OrdinalIgnoreCase) { "live", "movie", "series", "timeshift", "playlist" };

    /// <summary>
    /// Returns only the scheme, host, port, and path: user info, query, and fragment are removed, and an
    /// Xtream-style login in the path is replaced with <c>***</c>. Path tokens in other layouts are not
    /// recognized; use <see cref="RedactToOrigin"/> where the path is not needed.
    /// </summary>
    public static string RedactUrl(Uri uri)
    {
        if (uri == null)
        {
            return string.Empty;
        }

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty,
        };

        if (!uri.IsAbsoluteUri || !uri.IsFile)
        {
            builder.Path = MaskPathCredentials(builder.Path);
        }

        return builder.Uri.GetLeftPart(UriPartial.Path);
    }

    /// <inheritdoc cref="RedactUrl(Uri)"/>
    public static string RedactUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return RedactUrl(uri);
        }

        // If not a valid URI, return as-is (probably a file path)
        return url;
    }

    public static string? RedactAbsoluteUrlOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            return null;
        }

        return RedactUrl(uri);
    }

    /// <summary>
    /// Returns only the scheme, host, and port, or an empty string when <paramref name="value"/> is not an absolute
    /// URL with a host. Safe for any provider URL, because the path may carry tokens in an unknown layout.
    /// </summary>
    public static string RedactToOrigin(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped)
            : string.Empty;

    private static string MaskPathCredentials(string path)
    {
        var segments = path.Split('/');
        var used = Enumerable.Range(0, segments.Length).Where(i => segments[i].Length > 0).ToArray();

        // {prefix}/{user}/{pass}/...
        for (var i = 0; i + 3 < used.Length; i++)
        {
            if (CredentialPathPrefixes.Contains(segments[used[i]]))
            {
                segments[used[i + 1]] = Mask;
                segments[used[i + 2]] = Mask;
                return string.Join('/', segments);
            }
        }

        // {user}/{pass}/{numeric id}[.ext]
        if (used.Length >= 3 && IsNumericStreamId(segments[used[^1]]))
        {
            segments[used[^2]] = Mask;
            segments[used[^3]] = Mask;
        }

        return string.Join('/', segments);
    }

    private static bool IsNumericStreamId(string segment)
    {
        var dot = segment.IndexOf('.');
        var id = dot < 0 ? segment : segment[..dot];
        return id.Length > 0 && id.All(char.IsAsciiDigit);
    }
}
