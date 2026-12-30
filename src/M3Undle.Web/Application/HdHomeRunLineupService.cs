using System.Globalization;
using M3Undle.Web.Security;

namespace M3Undle.Web.Application;

public sealed record HdHomeRunLineupEntry(
    string ChannelId,
    string GuideNumber,
    string GuideName,
    string Url,
    string? TvgId,
    string? LogoUrl);

public sealed record HdHomeRunLineupResult(
    string SnapshotId,
    DateTime SnapshotCreatedUtc,
    IReadOnlyList<HdHomeRunLineupEntry> Channels);

public sealed class HdHomeRunLineupService
{
    public async Task<HdHomeRunLineupResult?> TryBuildActiveLineupAsync(
        string baseUrl,
        RenderedLineup lineup,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var channels = new List<HdHomeRunLineupEntry>();
        foreach (var resolved in EnumerateResolvedLiveChannels(lineup, cancellationToken))
        {
            channels.Add(new HdHomeRunLineupEntry(
                ChannelId: resolved.Channel.StreamKey,
                GuideNumber: resolved.GuideNumber,
                GuideName: resolved.GuideName,
                Url: $"{baseUrl}/hdhr/auto/v{resolved.GuideNumber}".ApplyClientAccessQuery(context),
                TvgId: resolved.Channel.TvgId,
                LogoUrl: resolved.Channel.LogoUrl));
        }

        return new HdHomeRunLineupResult(lineup.SnapshotId, lineup.SnapshotCreatedUtc, channels);
    }

    public string? TryResolveStreamKeyByGuideNumber(
        RenderedLineup lineup,
        string guideNumber,
        CancellationToken cancellationToken)
    {
        var normalizedGuideNumber = guideNumber.Trim();
        if (string.IsNullOrWhiteSpace(normalizedGuideNumber))
            return null;

        foreach (var resolved in EnumerateResolvedLiveChannels(lineup, cancellationToken))
        {
            if (string.Equals(resolved.GuideNumber, normalizedGuideNumber, StringComparison.Ordinal))
                return resolved.Channel.StreamKey;
        }

        return null;
    }

    private static IEnumerable<ResolvedLiveChannel> EnumerateResolvedLiveChannels(
        RenderedLineup lineup,
        CancellationToken cancellationToken)
    {
        var fallbackGuideNumber = 1000;

        foreach (var channel in lineup.Channels
            .Where(c => c.ContentType == "live")
            .OrderBy(c => c.TvgChno ?? int.MaxValue)
            // Channels without a number are given one by their place here, which moving a group must not change.
            .ThenBy(c => lineup.HasChosenOrder ? c.GroupTitle : null, StringComparer.Ordinal)
            .ThenBy(c => lineup.HasChosenOrder ? c.DisplayName : null, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var guideNumber = channel.TvgChno.HasValue
                ? channel.TvgChno.Value.ToString(CultureInfo.InvariantCulture)
                : (fallbackGuideNumber++).ToString(CultureInfo.InvariantCulture);

            yield return new ResolvedLiveChannel(channel, guideNumber, channel.DisplayName);
        }
    }

    private sealed record ResolvedLiveChannel(RenderedLineupChannel Channel, string GuideNumber, string GuideName);
}
