using System.Text.Json;
using M3Undle.Core.M3u;

namespace M3Undle.Web.Application;

public sealed record PublishedLiveChannel(int? Number, string DisplayName, string? GroupTitle);

/// <summary>
/// The live channels of a snapshot with their published numbers, stored beside its channel index so
/// the mapping page does not have to read the full index, which also holds all VOD and series.
/// </summary>
public static class PublishedLiveChannelStore
{
    private const string FileName = "live_channels.json";

    public static bool Exists(string channelIndexPath) => File.Exists(GetPath(channelIndexPath));

    public static async Task WriteAsync(
        string channelIndexPath, IEnumerable<ChannelIndexEntry> entries, CancellationToken cancellationToken)
    {
        var live = entries
            .Where(e => LiveClassifier.ClassifyContent(e.StreamUrl) is not ("vod" or "series"))
            .Select(e => new PublishedLiveChannel(e.TvgChno, e.DisplayName, e.GroupTitle))
            .ToList();

        await using var stream = File.Create(GetPath(channelIndexPath));
        await JsonSerializer.SerializeAsync(stream, live, cancellationToken: cancellationToken);
    }

    /// <summary>Returns an empty list for snapshots written before this file existed.</summary>
    public static async Task<List<PublishedLiveChannel>> ReadAsync(string channelIndexPath, CancellationToken cancellationToken)
    {
        if (!Exists(channelIndexPath))
            return [];

        await using var stream = File.OpenRead(GetPath(channelIndexPath));
        return await JsonSerializer.DeserializeAsync<List<PublishedLiveChannel>>(stream, cancellationToken: cancellationToken) ?? [];
    }

    private static string GetPath(string channelIndexPath)
        => Path.Combine(Path.GetDirectoryName(channelIndexPath)!, FileName);
}
