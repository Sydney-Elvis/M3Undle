using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using M3Undle.Web.Application;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using M3Undle.Web.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace M3Undle.Web.Tests.Authentication;

[TestClass]
public sealed class SecureByDefaultTests
{
    private const string Password = "correct horse battery";

    [TestMethod]
    [DataRow("/m3u/m3undle.m3u")]
    [DataRow("/xmltv/m3undle.xml")]
    [DataRow("/player_api.php")]
    [DataRow("/live/some-key")]
    [DataRow("/live/user/pass/1.ts")]
    [DataRow("/lineup.json")]
    [DataRow("/hdhr/discover.json")]
    [DataRow("/hdhr/auto/v1")]
    [DataRow("/tuner0/v1")]
    [DataRow("/api/v1/providers")]
    [DataRow("/api/v1/settings/endpoint-security")]
    [DataRow("/api/v1/logins")]
    public async Task NewInstall_ServesNothingBeforeSetup(string path)
    {
        await using var app = new App();
        using var client = app.NewClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("/status/streams")]
    [DataRow("/settings")]
    public async Task NewInstall_SendsPagesToTheSignIn(string path)
    {
        await using var app = new App();
        using var client = app.NewClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
        StringAssert.Contains(response.Headers.Location!.ToString(), "/Account/Login");
    }

    [TestMethod]
    public async Task FirstVisit_LeadsToSetup_AndTheCodeCreatesTheAdministrator()
    {
        await using var app = new App();
        using var client = app.NewClient();

        using var home = await client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.Redirect, home.StatusCode);
        StringAssert.Contains(home.Headers.Location!.ToString(), "/Account/Login");
        using var login = await client.GetAsync("/Account/Login");
        StringAssert.Contains(login.Headers.Location!.ToString(), "Account/Setup");

        using (var wrong = await SetUpAsync(client, "WRONGCOD"))
        {
            Assert.AreEqual(HttpStatusCode.OK, wrong.StatusCode);
            StringAssert.Contains(await wrong.Content.ReadAsStringAsync(), "not the setup code");
        }

        // Typed by hand, so capitals and spaces around it don't matter.
        using var created = await SetUpAsync(client, $" {app.Code.ToLowerInvariant()} ");
        Assert.AreEqual(HttpStatusCode.Redirect, created.StatusCode, await created.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/api/v1/providers")).StatusCode);

        // It works once. Another visitor gets the sign-in page.
        using var other = app.NewClient();
        using var again = await other.GetAsync("/Account/Setup");
        StringAssert.Contains(again.Headers.Location!.ToString(), "Account/Login");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/providers")).StatusCode);
    }

    [TestMethod]
    public async Task SetupCode_CannotBeGuessed()
    {
        await using var app = new App();
        using var client = app.NewClient();
        for (var i = 0; i < 10; i++)
            (await SetUpAsync(client, "WRONGCOD")).Dispose();

        using var response = await SetUpAsync(client, app.Code);

        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Too many wrong codes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/providers")).StatusCode);
    }

    [TestMethod]
    public async Task TurningPasswordsOff_NeedsAConfirmation()
    {
        await using var app = new App();
        using var client = await app.NewAdministratorAsync();

        using var playback = await client.PutAsJsonAsync("/api/v1/settings/endpoint-security", new { enabled = false });
        using var ui = await client.PutAsJsonAsync("/api/v1/settings/ui-access", new { signInRequired = false });
        Assert.AreEqual(HttpStatusCode.BadRequest, playback.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, ui.StatusCode);

        using var visitor = app.NewClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await visitor.GetAsync("/m3u/m3undle.m3u")).StatusCode);

        (await client.PutAsJsonAsync("/api/v1/settings/endpoint-security", new { enabled = false, confirmWithoutLogins = true })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync("/api/v1/settings/ui-access", new { signInRequired = false, confirmWithoutSignIn = true })).EnsureSuccessStatusCode();

        Assert.AreNotEqual(HttpStatusCode.Unauthorized, (await visitor.GetAsync("/m3u/m3undle.m3u")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await visitor.GetAsync("/api/v1/providers")).StatusCode);

        // And on again at once, without a restart.
        (await client.PutAsJsonAsync("/api/v1/settings/ui-access", new { signInRequired = true })).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await visitor.GetAsync("/api/v1/providers")).StatusCode);
    }

    [TestMethod]
    public async Task OtherPlaybackSettings_CanBeSavedBeforeTheFirstLoginExists()
    {
        await using var app = new App();
        using var client = await app.NewAdministratorAsync();

        using var response = await client.PutAsJsonAsync("/api/v1/settings/endpoint-security", new { enabled = true, defaultMaxStreams = 2 });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task HdhrWithoutPassword_IsOpenToTheAllowedNetworksOnly_AndNothingElseIs()
    {
        await using var app = new App();
        using var client = await app.NewAdministratorAsync();
        object Hdhr(string? networks) => new
        {
            enabled = true, discoveryEnabled = false, ssdpEnabled = false, siliconDustDiscoveryEnabled = false, passwordRequired = false, allowedNetworks = networks,
        };

        foreach (var refused in new[] { null, " ", "0.0.0.0/0", "home" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/v1/settings/hdhr", Hdhr(refused))).StatusCode, refused);
        (await client.PutAsJsonAsync("/api/v1/settings/hdhr", Hdhr("192.168.1.0/24"))).EnsureSuccessStatusCode();

        using var home = app.NewClient("192.168.1.20");
        using var outside = app.NewClient("203.0.113.9");
        foreach (var path in new[] { "/hdhr/discover.json", "/lineup_status.json", "/hdhr/auto/v1", "/auto/v1", "/tuner0/v1", "/hdhr/tune/some-key" })
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, (await outside.GetAsync(path)).StatusCode, path);
            Assert.IsFalse((await home.GetAsync(path)).StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, path);
        }

        foreach (var path in new[] { "/m3u/m3undle.m3u", "/live/some-key", "/live/user/pass/1.ts", "/api/v1/providers" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await home.GetAsync(path)).StatusCode, path);

        // A list that got lost some other way, such as a restore, doesn't open it to everyone.
        await app.UseDbAsync(db => db.SiteSettings.ExecuteUpdateAsync(x => x.SetProperty(y => y.HdhrAllowedNetworks, (string?)null)));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await home.GetAsync("/hdhr/discover.json")).StatusCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Upgrade_RequiresPasswords_AndKeepsLogins(bool loginsWereRequired)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .ConfigureWarnings(x => x.Ignore(RelationalEventId.PendingModelChangesWarning)).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("AddLoginLimits");
        await db.Database.ExecuteSqlAsync($"UPDATE site_settings SET endpoint_security_enabled = {loginsWereRequired}, authentication_enabled = 0");
        db.EndpointCredentials.Add(new EndpointCredential
        {
            EndpointCredentialId = "login-1", Username = "tv", NormalizedUsername = "TV", PasswordHash = "hash", AuthType = "password", Enabled = true,
            CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();

        var settings = await db.SiteSettings.AsNoTracking().SingleAsync();
        Assert.IsTrue(settings.AuthenticationEnabled);
        Assert.IsTrue(settings.EndpointSecurityEnabled);
        Assert.IsTrue(settings.HdhrPasswordRequired);
        Assert.IsTrue((await db.EndpointCredentials.AsNoTracking().SingleAsync()).Enabled);
    }

    // Fills in the setup page like a browser does.
    private static async Task<HttpResponseMessage> SetUpAsync(HttpClient client, string code)
    {
        var page = await client.GetStringAsync("/Account/Setup");
        var fields = Regex.Matches(page, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")
            .ToDictionary(x => x.Groups[1].Value, x => WebUtility.HtmlDecode(x.Groups[2].Value));
        fields["Input.Code"] = code;
        fields["Input.Username"] = "owner";
        fields["Input.Password"] = Password;
        fields["Input.Repeat"] = Password;
        return await client.PostAsync("/Account/Setup", new FormUrlEncodedContent(fields));
    }

    private sealed class App : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"m3undle-secure-{Guid.NewGuid():N}");

        public string Code => Services.GetRequiredService<AdminSetup>().Code;

        public HttpClient NewClient(string address = "192.0.2.10")
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Add("Test-Address", address);
            return client;
        }

        public async Task<HttpClient> NewAdministratorAsync()
        {
            var client = NewClient();
            using var response = await SetUpAsync(client, Code);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            return client;
        }

        public async Task UseDbAsync(Func<ApplicationDbContext, Task> action)
        {
            await using var scope = Services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_directory);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["M3Undle:Paths:DataDirectory"] = _directory,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.Remove(services.Single(x => x.ServiceType == typeof(DbContextOptions<ApplicationDbContext>)));
                services.AddDbContext<ApplicationDbContext>(x => x.UseSqlite(WebApplicationFactoryTestCleanup.CreateSqliteConnectionString(_directory))
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)));
                services.AddSingleton<IStartupFilter, AddressFilter>();
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await WebApplicationFactoryTestCleanup.DeleteDirectoryWhenUnlockedAsync(_directory);
        }
    }

    // The test server has no real connections, so the address comes from a header.
    private sealed class AddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(context.Request.Headers["Test-Address"].ToString());
                return rest(context);
            });
            next(app);
        };
    }
}
