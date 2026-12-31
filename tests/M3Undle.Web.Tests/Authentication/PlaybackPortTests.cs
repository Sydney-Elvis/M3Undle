using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using M3Undle.Web.Application;
using M3Undle.Web.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Authentication;

[TestClass]
public sealed class PlaybackPortTests
{
    private const int UiPort = 8080;
    private const int Port = 8090;

    // Adding to this list opens an address to the internet.
    private static readonly string[] Allowed =
    [
        "m3u/m3undle.m3u", "xmltv/m3undle.xml", "stream/{streamKey}",
        "live/{streamKey}", "live/{streamKey}/{*tail}",
        "movie/{streamKey}", "movie/{streamKey}/{*tail}",
        "vod/{streamKey}", "vod/{streamKey}/{*tail}",
        "series/{streamKey}", "series/{streamKey}/{*tail}",
        "hls/{streamKey}/index.m3u8", "hls/{streamKey}/proxy", "hls/generated/{sessionId}/{*asset}",
        "player_api.php", "get.php", "xmltv.php",
        "live/{xtreamUser}/{xtreamPass}/{streamId}", "live/{xtreamUser}/{xtreamPass}/{streamId}/{*tail}",
        "movie/{xtreamUser}/{xtreamPass}/{streamId}", "movie/{xtreamUser}/{xtreamPass}/{streamId}/{*tail}",
        "series/{xtreamUser}/{xtreamPass}/{streamId}", "series/{xtreamUser}/{xtreamPass}/{streamId}/{*tail}",
        "hls/{xtreamUser}/{xtreamPass}/{streamId}/index.m3u8", "hls/{xtreamUser}/{xtreamPass}/{streamKey}/proxy",
        "hls/generated/{xtreamUser}/{xtreamPass}/{sessionId}/{*asset}",
    ];

    [TestMethod]
    public async Task EveryRoute_OnThePlaybackPort_IsPlaybackBehindALogin_OrDoesNotExist()
    {
        await using var app = new LoginTests.App(Port);
        await app.SeedAsync();
        await RequireLoginsAsync(app, false);

        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var open = routes.Where(x => x.Metadata.GetMetadata<LoginAlwaysRequired>() is not null).Select(Pattern).Distinct().ToList();
        CollectionAssert.AreEquivalent(Allowed, open);

        // Asked without a login: 401 means the address exists on this port, 404 that it does not.
        var requests = routes
            .Select(x => (Pattern: Pattern(x), Method: x.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.FirstOrDefault() ?? "GET"))
            .Distinct()
            .ToList();
        Assert.IsGreaterThan(150, requests.Count);
        foreach (var (pattern, method) in requests)
        {
            var path = "/" + Regex.Replace(pattern, @"\{[^}]*\}", "1");
            var context = await SendAsync(app, Port, path, method);
            // A few other routes have the shape of a playback one, such as {tail} matching a file name.
            var expected = Allowed.Contains(pattern) ? 401 : 404;
            Assert.AreEqual(expected, context.Response.StatusCode, $"{method} {path} ({pattern})");
        }
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/logins")]
    [DataRow("/Account/Login")]
    [DataRow("/_blazor/negotiate")]
    [DataRow("/_framework/blazor.web.js")]
    [DataRow("/app.css")]
    [DataRow("/api/v1/profiles")]
    [DataRow("/internal/relay/provider-1/profile-1-channel")]
    [DataRow("/metrics")]
    [DataRow("/livez")]
    [DataRow("/health")]
    [DataRow("/openapi/v1.json")]
    [DataRow("/discover.json")]
    [DataRow("/hdhr/lineup.json")]
    [DataRow("/auto/v1")]
    public async Task TheWebUi_IsNotOnThePlaybackPort_WhateverTheClientClaims(string path)
    {
        await using var app = new LoginTests.App(Port);
        await app.SeedAsync();

        var context = await SendAsync(app, Port, path + "?username=main&password=" + LoginTests.Password, configure: x =>
        {
            x.Request.Host = new HostString("localhost", UiPort);
            x.Request.Headers["X-Forwarded-Host"] = $"localhost:{UiPort}";
            x.Request.Headers["X-Forwarded-Port"] = UiPort.ToString();
            x.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        });

        Assert.AreEqual(404, context.Response.StatusCode);
        Assert.AreEqual("", await BodyAsync(context));
    }

    [TestMethod]
    public async Task ALoginIsAlwaysRequired_AndDecidesTheProfile_EvenWhileLoginsAreOffElsewhere()
    {
        await using var app = new LoginTests.App(Port);
        await app.SeedAsync();
        await RequireLoginsAsync(app, false);

        var open = await SendAsync(app, UiPort, "/m3u/m3undle.m3u");
        Assert.AreEqual(200, open.Response.StatusCode);
        StringAssert.Contains(await BodyAsync(open), "Sports One");

        Assert.AreEqual(401, (await SendAsync(app, Port, "/m3u/m3undle.m3u")).Response.StatusCode);
        Assert.AreEqual(401, (await SendAsync(app, Port, "/m3u/m3undle.m3u?username=kids&password=wrong")).Response.StatusCode);
        Assert.AreEqual(401, (await SendAsync(app, Port, "/live/kids/wrong/1.ts")).Response.StatusCode);

        var playlist = await SendAsync(app, Port, $"/m3u/m3undle.m3u?{Credentials("kids")}", configure: x => x.Request.Host = new HostString("tv.example.com", 9000));
        var body = await BodyAsync(playlist);
        Assert.AreEqual(200, playlist.Response.StatusCode, body);
        StringAssert.Contains(body, "Cartoon One");
        Assert.IsFalse(body.Contains("Sports One", StringComparison.Ordinal));
        StringAssert.Contains(body, "http://tv.example.com:9000/");

        var account = await SendAsync(app, Port, "/player_api.php", "POST", x =>
        {
            x.Request.ContentType = "application/x-www-form-urlencoded";
            var form = Encoding.UTF8.GetBytes(Credentials("kids"));
            x.Request.ContentLength = form.Length;
            x.Request.Body = new MemoryStream(form);
        });
        Assert.AreEqual(200, account.Response.StatusCode);
        StringAssert.Contains(await BodyAsync(account), "\"auth\":1");
    }

    [TestMethod]
    [DataRow("172.20.0.5", "https://tv.example.com/")]
    [DataRow("203.0.113.9", "http://tv.example.com/")]
    public async Task BehindAProxy_PlaylistsUseHttps_OnlyWhenTheProxyIsTrusted(string proxy, string expected)
    {
        await using var app = new LoginTests.App(Port, trustedNetworks: "10.0.0.0/8, 172.16.0.0/12");
        await app.SeedAsync();

        var playlist = await SendAsync(app, Port, $"/m3u/m3undle.m3u?{Credentials("kids")}", configure: x =>
        {
            x.Connection.RemoteIpAddress = IPAddress.Parse(proxy);
            x.Request.Host = new HostString("tv.example.com");
            x.Request.Headers["X-Forwarded-For"] = "198.51.100.7";
            x.Request.Headers["X-Forwarded-Proto"] = "https";
        });

        StringAssert.Contains(await BodyAsync(playlist), expected);
    }

    [TestMethod]
    public void TrustedProxies_CanBeAnArray_OrCommaSeparated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TrustedProxies"] = "192.168.1.1, 192.168.1.2",
            ["TrustedNetworks:0"] = "10.0.0.0/8",
            ["TrustedNetworks:1"] = "172.16.0.0/12",
            ["ForwardLimit"] = "2",
        }).Build();

        var options = ReverseProxyOptions.Read(configuration);

        CollectionAssert.AreEqual(new[] { "192.168.1.1", "192.168.1.2" }, options.TrustedProxies);
        CollectionAssert.AreEqual(new[] { "10.0.0.0/8", "172.16.0.0/12" }, options.TrustedNetworks);
        Assert.AreEqual(2, options.ForwardLimit);
    }

    [TestMethod]
    public async Task Responses_OnThePlaybackPort_AreNeverStoredByACdn()
    {
        await using var app = new LoginTests.App(Port);
        await app.SeedAsync();
        await app.SetLimitsAsync(0, null);

        foreach (var path in new[] { $"/m3u/m3undle.m3u?{Credentials("main")}", $"/live/keymain000000001?{Credentials("main")}", "/movie/main/wrong/1.mkv" })
        {
            var context = await SendAsync(app, Port, path);
            Assert.AreEqual("no-store", context.Response.Headers.CacheControl.ToString(), path);
            context.Abort();
        }
    }

    [TestMethod]
    public async Task WithoutAPlaybackPort_NothingChanges()
    {
        await using var app = new LoginTests.App();
        await app.SeedAsync();
        await RequireLoginsAsync(app, false);

        Assert.AreEqual(200, (await SendAsync(app, Port, "/m3u/m3undle.m3u")).Response.StatusCode);
        Assert.AreEqual(200, (await SendAsync(app, Port, "/livez")).Response.StatusCode);
    }

    [TestMethod]
    [DataRow("/hls/keymain000000001/proxy?")]
    [DataRow("/hls/main/PASSWORD/keymain000000001/proxy?")]
    public async Task HlsProxy_RefusesAnAddressThatDidNotComeFromAPlaylist(string path)
    {
        await using var app = new LoginTests.App(Port);
        await app.SeedAsync();
        await app.SetLimitsAsync(0, null);
        var u = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes("http://192.168.1.1/admin"));
        path = path.Replace("PASSWORD", LoginTests.Password);

        foreach (var port in new[] { UiPort, Port })
        {
            Assert.AreEqual(403, (await SendAsync(app, port, $"{path}{Credentials("main")}&u={u}")).Response.StatusCode);
            Assert.AreEqual(403, (await SendAsync(app, port, $"{path}{Credentials("main")}&u={u}&s=made-up")).Response.StatusCode);
        }
    }

    [TestMethod]
    [DataRow("http://+:5004;http://+:8080", "5004;8080", "http://+:5004;http://+:8080;http://*:8090")]
    [DataRow(null, "5004;8080", "http://*:5004;http://*:8080;http://*:8090")]
    [DataRow(null, null, "http://localhost:5000;http://*:8090")]
    public void ListenUrls_KeepsThePortsAlreadyConfigured(string? urls, string? ports, string expected)
        => Assert.AreEqual(expected, new PlaybackPort(Port).ListenUrls(Configuration(urls, ports)));

    [TestMethod]
    public void ListenUrls_RefusesAPortTheWebUiUses()
    {
        var error = Assert.ThrowsExactly<InvalidOperationException>(() => new PlaybackPort(8080).ListenUrls(Configuration("http://+:8080", null)));
        StringAssert.Contains(error.Message, "M3UNDLE_PLAYBACK_PORT is 8080");
    }

    [TestMethod]
    public void Parse_IsOffWhenEmpty_AndRefusesAnythingButAPort()
    {
        Assert.IsNull(PlaybackPort.Parse(null).Port);
        Assert.IsNull(PlaybackPort.Parse(" ").Port);
        Assert.AreEqual(8090, PlaybackPort.Parse(" 8090 ").Port);
        foreach (var value in new[] { "0", "65536", "-1", "8090:8090", "yes" })
            Assert.ThrowsExactly<InvalidOperationException>(() => PlaybackPort.Parse(value));
    }

    private static IConfiguration Configuration(string? urls, string? ports) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = urls, ["http_ports"] = ports })
        .Build();

    private static string Pattern(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText!.TrimStart('/');

    private static string Credentials(string login) => $"username={login}&password={LoginTests.Password}";

    private static Task RequireLoginsAsync(LoginTests.App app, bool required) =>
        app.UseDbAsync(db => db.SiteSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.EndpointSecurityEnabled, required)));

    private static Task<HttpContext> SendAsync(LoginTests.App app, int port, string url, string method = "GET", Action<HttpContext>? configure = null)
        => app.Server.SendAsync(context =>
        {
            var query = url.IndexOf('?');
            context.Connection.LocalPort = port;
            context.Request.Method = method;
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost", port);
            context.Request.Path = query < 0 ? url : url[..query];
            context.Request.QueryString = new QueryString(query < 0 ? null : url[query..]);
            configure?.Invoke(context);
        });

    private static async Task<string> BodyAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }
}
