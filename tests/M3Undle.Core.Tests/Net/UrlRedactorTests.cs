using System;
using M3Undle.Core.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Core.Tests.Net;

[TestClass]
public class UrlRedactorTests
{
    [TestMethod]
    public void RedactUrl_RemovesQueryString()
    {
        var url = "http://host.com/get.php?username=user&password=secret";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://host.com/get.php", result);
    }

    [TestMethod]
    public void RedactUrl_RemovesFragment()
    {
        var url = "http://host.com/page#section";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://host.com/page", result);
    }

    [TestMethod]
    public void RedactUrl_PreservesPath()
    {
        var url = "https://host.com/api/v1/playlist.m3u?token=secret";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("https://host.com/api/v1/playlist.m3u", result);
    }

    [TestMethod]
    public void RedactUrl_PreservesPort()
    {
        var url = "http://host.com:8080/api?key=secret";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://host.com:8080/api", result);
    }

    [TestMethod]
    public void RedactUrl_HandlesHttps()
    {
        var url = "https://secure.com/data?auth=token";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("https://secure.com/data", result);
    }

    [TestMethod]
    public void RedactUrl_HandlesComplexQueryString()
    {
        var url = "http://host.com/get.php?username=user&password=pass&type=m3u_plus&output=ts";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://host.com/get.php", result);
    }

    [TestMethod]
    public void RedactUrl_HandlesUrlWithoutQueryString()
    {
        var url = "http://host.com/playlist.m3u";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://host.com/playlist.m3u", result);
    }

    [TestMethod]
    public void RedactUrl_HandlesEmptyString()
    {
        var result = UrlRedactor.RedactUrl(string.Empty);
        Assert.AreEqual(string.Empty, result);
    }

    [TestMethod]
    public void RedactUrl_HandlesNull()
    {
        var result = UrlRedactor.RedactUrl((string)null!);
        Assert.AreEqual(string.Empty, result);
    }

    [TestMethod]
    public void RedactUrl_HandlesFilePath()
    {
        var path = "/path/to/file.m3u";
        var result = UrlRedactor.RedactUrl(path);
        // On Unix-like systems, /path/to/file.m3u is treated as an absolute file URI
        // and becomes file:///path/to/file.m3u
        // We should accept either the original path or the file URI
        var isValidResult = result == path || result == "file:///path/to/file.m3u";
        Assert.IsTrue(isValidResult, $"Expected either '{path}' or 'file:///path/to/file.m3u', but got '{result}'");
    }

    [TestMethod]
    public void RedactUrl_WithUri_RemovesQueryString()
    {
        var uri = new Uri("http://host.com/get.php?username=user&password=secret");
        var result = UrlRedactor.RedactUrl(uri);
        Assert.AreEqual("http://host.com/get.php", result);
    }

    [TestMethod]
    public void RedactUrl_WithUri_HandlesNull()
    {
        var result = UrlRedactor.RedactUrl((Uri)null!);
        Assert.AreEqual(string.Empty, result);
    }

    [TestMethod]
    public void RedactUrl_RemovesUserInfoCredentials()
    {
        var url = "http://user:password@example.com/stream";
        var result = UrlRedactor.RedactUrl(url);
        Assert.AreEqual("http://example.com/stream", result);
    }

    [TestMethod]
    public void RedactAbsoluteUrlOrNull_Null_ReturnsNull()
        => Assert.IsNull(UrlRedactor.RedactAbsoluteUrlOrNull(null));

    [TestMethod]
    public void RedactAbsoluteUrlOrNull_Empty_ReturnsNull()
        => Assert.IsNull(UrlRedactor.RedactAbsoluteUrlOrNull(""));

    [TestMethod]
    public void RedactAbsoluteUrlOrNull_NotAUrl_ReturnsNull()
        => Assert.IsNull(UrlRedactor.RedactAbsoluteUrlOrNull("not-a-url"));

    [TestMethod]
    public void RedactAbsoluteUrlOrNull_StripsQueryString()
    {
        var result = UrlRedactor.RedactAbsoluteUrlOrNull("http://example.com/live/stream?user=alice&pass=secret");
        Assert.AreEqual("http://example.com/live/stream", result);
    }

    [TestMethod]
    public void RedactAbsoluteUrlOrNull_StripsCredentialsAndQueryString()
    {
        var result = UrlRedactor.RedactAbsoluteUrlOrNull("http://admin:secret@example.com/live?token=abc&output=ts");
        Assert.AreEqual("http://example.com/live", result);
    }

    [TestMethod]
    [DataRow("http://example.invalid:8080/live/alice/s3cret/101.ts", "http://example.invalid:8080/live/***/***/101.ts")]
    [DataRow("http://example.invalid/movie/alice/s3cret/7.mkv?x=1", "http://example.invalid/movie/***/***/7.mkv")]
    [DataRow("http://example.invalid/SERIES/alice/s3cret/7.mp4", "http://example.invalid/SERIES/***/***/7.mp4")]
    [DataRow("http://example.invalid/timeshift/alice/s3cret/60/2026-01-01:10-00/5.ts", "http://example.invalid/timeshift/***/***/60/2026-01-01:10-00/5.ts")]
    [DataRow("http://example.invalid/playlist/alice/s3cret/m3u_plus", "http://example.invalid/playlist/***/***/m3u_plus")]
    [DataRow("http://example.invalid/panel/live/alice/s3cret/101", "http://example.invalid/panel/live/***/***/101")]
    [DataRow("http://example.invalid/alice/s3cret/12345", "http://example.invalid/***/***/12345")]
    [DataRow("http://example.invalid/alice/s3cret/12345.m3u8", "http://example.invalid/***/***/12345.m3u8")]
    [DataRow("http://example.invalid//alice//s3cret/12345.ts", "http://example.invalid//***//***/12345.ts")]
    [DataRow("http://example.invalid/alice%2Fx/s3%20cret/12345.ts", "http://example.invalid/***/***/12345.ts")]
    public void RedactUrl_MasksXtreamLoginInPath(string url, string expected)
        => Assert.AreEqual(expected, UrlRedactor.RedactUrl(url));

    [TestMethod]
    [DataRow("https://example.invalid/api/v1/playlist.m3u")]
    [DataRow("http://example.invalid/channels/news/index.m3u8")]
    [DataRow("http://example.invalid/stream/12345")]
    [DataRow("http://example.invalid/")]
    public void RedactUrl_LeavesOrdinaryPathsAlone(string url)
        => Assert.AreEqual(url, UrlRedactor.RedactUrl(url));

    [TestMethod]
    [DataRow("http://alice:s3cret@example.invalid:8080/hls/s3cret/1.ts?token=s3cret", "http://example.invalid:8080")]
    [DataRow("https://example.invalid/hooks/s3cret", "https://example.invalid")]
    [DataRow("not-a-url s3cret", "")]
    [DataRow(null, "")]
    public void RedactToOrigin_KeepsOnlySchemeHostAndPort(string? url, string expected)
        => Assert.AreEqual(expected, UrlRedactor.RedactToOrigin(url));
}
