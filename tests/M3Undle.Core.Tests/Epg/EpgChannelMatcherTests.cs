using M3Undle.Core.Epg;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Core.Tests.Epg;

[TestClass]
public sealed class EpgChannelMatcherTests
{
    // -------------------------------------------------------------------------
    // NormalizeName
    // -------------------------------------------------------------------------

    [TestMethod]
    public void NormalizeName_Null_ReturnsEmpty()
        => Assert.AreEqual(string.Empty, EpgChannelMatcher.NormalizeName(null));

    [TestMethod]
    public void NormalizeName_Whitespace_ReturnsEmpty()
        => Assert.AreEqual(string.Empty, EpgChannelMatcher.NormalizeName("   "));

    [TestMethod]
    public void NormalizeName_LowercasesInput()
        => Assert.AreEqual("cnn", EpgChannelMatcher.NormalizeName("CNN"));

    [TestMethod]
    public void NormalizeName_StripsPunctuation()
        => Assert.AreEqual("cnn us", EpgChannelMatcher.NormalizeName("CNN-US!"));

    [TestMethod]
    public void NormalizeName_CollapsesWhitespace()
        => Assert.AreEqual("cnn us", EpgChannelMatcher.NormalizeName("CNN  US"));

    [TestMethod]
    public void NormalizeName_PreservesAlphanumeric()
        => Assert.AreEqual("espn2", EpgChannelMatcher.NormalizeName("ESPN2"));

    // -------------------------------------------------------------------------
    // Tokenize
    // -------------------------------------------------------------------------

    [TestMethod]
    public void Tokenize_SplitsOnSpaces()
    {
        var tokens = EpgChannelMatcher.Tokenize("cnn us hd");
        Assert.HasCount(3, tokens);
    }

    [TestMethod]
    public void Tokenize_Null_ReturnsEmpty()
        => Assert.IsEmpty(EpgChannelMatcher.Tokenize(null));

    [TestMethod]
    public void Tokenize_PunctuationOnly_ReturnsEmpty()
        => Assert.IsEmpty(EpgChannelMatcher.Tokenize("---!!!"));

    // -------------------------------------------------------------------------
    // FindBestMatch
    // -------------------------------------------------------------------------

    [TestMethod]
    public void FindBestMatch_ExactTvgId_ReturnsAutoIdMatch()
    {
        var match = EpgChannelMatcher.FindBestMatch(
            new EpgChannelMatchCandidate("Something Else", "cnn.us", null),
            [new EpgChannelRecord("source-1", "cnn.us", "CNN", null)]);

        Assert.IsNotNull(match);
        Assert.AreEqual("cnn.us", match.Channel.XmltvChannelId);
        Assert.AreEqual("auto_id", match.Mode);
        Assert.AreEqual(1.0f, match.Confidence);
    }

    [TestMethod]
    public void FindBestMatch_NormalizedDisplayName_ReturnsAutoNameMatch()
    {
        var match = EpgChannelMatcher.FindBestMatch(
            new EpgChannelMatchCandidate("CNN-US!", null, null),
            [new EpgChannelRecord("source-1", "cnn.us", "CNN US", null)]);

        Assert.IsNotNull(match);
        Assert.AreEqual("cnn.us", match.Channel.XmltvChannelId);
        Assert.AreEqual("auto_name", match.Mode);
        Assert.AreEqual(0.9f, match.Confidence);
    }

    [TestMethod]
    public void FindBestMatch_NormalizedTvgName_ReturnsAutoNameMatch()
    {
        var match = EpgChannelMatcher.FindBestMatch(
            new EpgChannelMatchCandidate("Unrelated", null, "CNN-US!"),
            [new EpgChannelRecord("source-1", "cnn.us", "CNN US", null)]);

        Assert.IsNotNull(match);
        Assert.AreEqual("cnn.us", match.Channel.XmltvChannelId);
        Assert.AreEqual("auto_name", match.Mode);
        Assert.AreEqual(0.9f, match.Confidence);
    }

    [TestMethod]
    public void FindBestMatch_FuzzyTokenOverlap_ReturnsAutoFuzzyMatch()
    {
        var match = EpgChannelMatcher.FindBestMatch(
            new EpgChannelMatchCandidate("ESPN Deportes HD", null, null),
            [new EpgChannelRecord("source-1", "espn.deportes", "ESPN Deportes", null)]);

        Assert.IsNotNull(match);
        Assert.AreEqual("espn.deportes", match.Channel.XmltvChannelId);
        Assert.AreEqual("auto_fuzzy", match.Mode);
        Assert.AreEqual(2f / 3f, match.Confidence, 0.0001f);
    }

    [TestMethod]
    public void FindBestMatch_EqualFuzzyScores_ReturnsEarliestGuideChannel()
    {
        var index = new EpgChannelIndex([
            new EpgChannelRecord("source-1", "unrelated", "Weather", null),
            new EpgChannelRecord("source-1", "first", "Alpha News East", null),
            new EpgChannelRecord("source-1", "second", "News Alpha West", null)]);

        Assert.AreEqual("first", index.FindBestMatch(new EpgChannelMatchCandidate("News Alpha", null, null))?.Channel.XmltvChannelId);
    }

    [TestMethod]
    public void FindBestMatch_RepeatedWords_CountOnce()
    {
        var match = new EpgChannelIndex([new EpgChannelRecord("source-1", "a", "Movie Movie Max", null)])
            .FindBestMatch(new EpgChannelMatchCandidate("Movie Max Max HD", null, null));

        Assert.AreEqual(2f / 3f, match!.Confidence, 0.0001f);
    }

    // The word index must give exactly what scoring every guide channel gives.
    [TestMethod]
    public void FindBestMatch_FuzzyResults_EqualFullScan()
    {
        string[] words = ["News", "Sports", "Movie", "Kids", "East", "West", "HD", "Plus", "One", "TV"];
        var random = new Random(7);
        string Name() => string.Join(' ', Enumerable.Range(0, random.Next(1, 6)).Select(_ => words[random.Next(words.Length)]));
        var guide = Enumerable.Range(0, 300).Select(i => new EpgChannelRecord("source-1", $"g{i}", Name(), null)).ToList();
        var index = new EpgChannelIndex(guide);
        var fuzzy = 0;

        for (var i = 0; i < 300; i++)
        {
            var name = Name() + (i % 2 == 0 ? " Extra" : "");
            var actual = index.FindBestMatch(new EpgChannelMatchCandidate(name, null, null));
            if (actual is { Mode: not "auto_fuzzy" }) continue;

            var query = EpgChannelMatcher.Tokenize(name).ToHashSet();
            var expected = guide
                .Select(g => (g, Words: EpgChannelMatcher.Tokenize(g.DisplayName).ToHashSet()))
                .Select(x => (x.g, Score: (float)x.Words.Intersect(query).Count() / x.Words.Union(query).Count()))
                .Where(x => x.Score >= 0.6f)
                .OrderByDescending(x => x.Score)
                .FirstOrDefault();

            Assert.AreEqual(expected.g?.XmltvChannelId, actual?.Channel.XmltvChannelId, name);
            if (actual is null) continue;
            Assert.AreEqual(expected.Score, actual.Confidence, name);
            fuzzy++;
        }

        Assert.IsGreaterThan(20, fuzzy, "The sample must exercise fuzzy matching.");
    }

    [TestMethod]
    public void FindBestMatch_NoMatch_ReturnsNull()
    {
        var match = EpgChannelMatcher.FindBestMatch(
            new EpgChannelMatchCandidate("CNN", null, null),
            [new EpgChannelRecord("source-1", "espn.us", "ESPN", null)]);

        Assert.IsNull(match);
    }
}
