namespace M3Undle.Core.Epg;

/// <summary>
/// Finds the guide channel whose name shares the most words with a given name. Only guide channels
/// with a word in common are scored, so a lookup does not read the whole guide.
/// </summary>
internal sealed class EpgFuzzyNameIndex
{
    private const float MinScore = 0.6f;

    private readonly IReadOnlyList<EpgChannelRecord> _channels;
    private readonly int[] _wordCounts;
    private readonly Dictionary<string, List<int>> _channelsByWord = new(StringComparer.OrdinalIgnoreCase);

    public EpgFuzzyNameIndex(IReadOnlyList<EpgChannelRecord> channels)
    {
        _channels = channels;
        _wordCounts = new int[channels.Count];

        for (var i = 0; i < channels.Count; i++)
        {
            foreach (var word in DistinctWords(channels[i].DisplayName))
            {
                _wordCounts[i]++;
                if (!_channelsByWord.TryGetValue(word, out var indexes))
                    _channelsByWord[word] = indexes = [];
                indexes.Add(i);
            }
        }
    }

    /// <summary>Scores by shared words over all words. The earliest guide channel wins a tie.</summary>
    public EpgChannelMatch? FindBestMatch(string? displayName)
    {
        var words = DistinctWords(displayName);
        var sharedByChannel = new Dictionary<int, int>();
        foreach (var word in words)
        {
            if (!_channelsByWord.TryGetValue(word, out var indexes))
                continue;
            foreach (var i in indexes)
                sharedByChannel[i] = sharedByChannel.GetValueOrDefault(i) + 1;
        }

        var best = -1;
        var bestScore = 0f;
        foreach (var (i, shared) in sharedByChannel)
        {
            var score = (float)shared / (words.Count + _wordCounts[i] - shared);
            if (score >= MinScore && (score > bestScore || (score == bestScore && i < best)))
            {
                best = i;
                bestScore = score;
            }
        }

        return best < 0 ? null : new EpgChannelMatch(_channels[best], "auto_fuzzy", bestScore);
    }

    private static List<string> DistinctWords(string? name)
        => EpgChannelMatcher.Tokenize(name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
