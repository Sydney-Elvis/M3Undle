using System.Net;
using System.Text.Json;
using M3Undle.Web.Application;
using M3Undle.Web.Contracts;
using M3Undle.Web.Data;
using M3Undle.Web.Data.Entities;
using M3Undle.Web.Security;
using M3Undle.Web.Tests.TestSupport;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace M3Undle.Web.Tests.Authentication;

[TestClass]
public sealed class LoginTests
{
    internal const string Password = "first-password";

    [TestMethod]
    public async Task Create_NeedsAProfileAndAUsablePassword_AndAUniqueUsername()
    {
        await using var test = await Setup.CreateAsync();

        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids", profileId: null), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids", profileId: "missing"), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids", password: null), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids", password: "short"), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids", password: "with/slash&more"), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("kids tv"), default)).Error);
        Assert.IsEmpty(await test.Logins.ListAsync(default));

        Assert.IsNull((await test.Logins.CreateAsync(Request("kids"), default)).Error);
        Assert.IsNotNull((await test.Logins.CreateAsync(Request("KIDS"), default)).Error);
        Assert.IsNull((await test.Logins.CreateAsync(Request("main", password: LoginService.GeneratePassword()), default)).Error);

        var login = (await test.Logins.ListAsync(default)).First();
        Assert.AreEqual(("kids", "kids", "profile-1", true), (login.Name, login.Username, login.ProfileId, login.Enabled));
    }

    [TestMethod]
    public async Task Update_WithoutAPassword_KeepsIt_AndANamedProfileCannotBeRemoved()
    {
        await using var test = await Setup.CreateAsync();
        var id = await test.AddAsync("kids", "profile-2");

        Assert.IsNull(await test.Logins.UpdateAsync(id, new SaveLoginRequest { Name = "Kids TV", Username = "kids", ProfileId = "profile-1" }, default));
        Assert.IsNotNull(await test.ValidateAsync("kids", Password));
        Assert.IsNotNull(await test.Logins.UpdateAsync(id, new SaveLoginRequest { Username = "kids", ProfileId = null }, default));

        var login = (await test.Logins.ListAsync(default)).Single();
        Assert.AreEqual(("Kids TV", "profile-1"), (login.Name, login.ProfileId));
    }

    [TestMethod]
    public async Task LoginFromAnEarlierVersion_KeepsFollowingTheActiveProfile_AndItsOldUsername()
    {
        await using var test = await Setup.CreateAsync();
        var result = await test.UseSettingsAsync(s => s.UpdateAsync(new UpdateEndpointSecurityCommand(true, "living room", "abc", null, null, true), default));
        Assert.IsTrue(result.Succeeded, result.Error);
        var login = (await test.Logins.ListAsync(default)).Single();
        Assert.IsNull(login.ProfileId);

        Assert.IsNull(await test.Logins.UpdateAsync(login.LoginId, new SaveLoginRequest { Name = "Old", Username = "living room" }, default));
        Assert.IsNotNull(await test.ValidateAsync("living room", "abc"));
    }

    [TestMethod]
    public async Task ProfileWithALogin_CannotBeDeleted()
    {
        await using var test = await Setup.CreateAsync();
        var id = await test.AddAsync("kids", "profile-2");
        await using var db = test.CreateDb();

        StringAssert.Contains(await LoginService.DescribeProfileUseAsync(db, "profile-2", default), "kids");
        Assert.IsNull(await LoginService.DescribeProfileUseAsync(db, "profile-1", default));

        Assert.IsNull(await test.Logins.DeleteAsync(id, default));
        Assert.IsNull(await LoginService.DescribeProfileUseAsync(db, "profile-2", default));
        Assert.AreEqual(0, await db.EndpointAccessBindings.CountAsync());
        Assert.AreEqual(LoginService.LoginMissing, await test.Logins.DeleteAsync(id, default));
    }

    [TestMethod]
    public async Task TurningTheRequirementOffAndOn_LeavesADisabledLoginDisabled()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddAsync("main", "profile-1");
        var kids = await test.AddAsync("kids", "profile-2");
        Assert.IsNull(await test.Logins.UpdateAsync(kids, new SaveLoginRequest { Username = "kids", ProfileId = "profile-2", Enabled = false }, default));

        foreach (var required in new[] { true, false, true })
        {
            var result = await test.UseSettingsAsync(s => s.UpdateAsync(new UpdateEndpointSecurityCommand(required, null, null, null, null, true, ConfirmWithoutLogins: !required), default));
            Assert.IsTrue(result.Succeeded, result.Error);
        }

        Assert.IsNotNull(await test.ValidateAsync("main", Password));
        Assert.IsNull(await test.ValidateAsync("kids", Password));
    }

    [TestMethod]
    public async Task RequiringLogins_IsRefused_WhenNoneCouldBeUsed()
    {
        await using var test = await Setup.CreateAsync();
        var command = new UpdateEndpointSecurityCommand(true, null, null, null, null, true);
        Assert.IsTrue((await test.UseSettingsAsync(s => s.UpdateAsync(command with { Enabled = false, ConfirmWithoutLogins = true }, default))).Succeeded);
        Assert.IsFalse((await test.UseSettingsAsync(s => s.UpdateAsync(command, default))).Succeeded);

        var id = await test.AddAsync("kids", "profile-2");
        await test.Logins.UpdateAsync(id, new SaveLoginRequest { Username = "kids", ProfileId = "profile-2", Enabled = false }, default);
        var result = await test.UseSettingsAsync(s => s.UpdateAsync(command, default));
        Assert.IsFalse(result.Succeeded);
        Assert.IsFalse(result.Settings.Enabled);
    }

    [TestMethod]
    public async Task GuessingAPassword_IsSlowedDown_WithoutLockingOutTheDeviceThatHasIt()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddAsync("kids", "profile-2");
        Assert.IsNotNull(await test.ValidateAsync("kids", Password), "The TV signs in once.");

        for (var i = 0; i < LoginGuard.Allowance; i++)
            Assert.IsNull(await test.ValidateAsync("kids", $"guess-{i}"));

        Assert.IsNotNull(await test.ValidateAsync("kids", Password), "The TV is recognised, from the same address.");
        Assert.IsFalse(test.Guard.TryTake("192.0.2.1", await test.LoginIdAsync("kids")));
        Assert.IsNotNull(await test.ValidateAsync("kids", Password, "192.0.2.2"));

        test.Time.Advance(LoginGuard.RefillInterval);
        Assert.IsTrue(test.Guard.TryTake("192.0.2.1", await test.LoginIdAsync("kids")));
        Assert.IsFalse(test.Guard.TryTake("192.0.2.1", await test.LoginIdAsync("kids")));
    }

    [TestMethod]
    public async Task ChangedPassword_StopsTheOldOneAtOnce_AndRightPasswordsNeverUseUpTries()
    {
        await using var test = await Setup.CreateAsync();
        var id = await test.AddAsync("kids", "profile-2");
        Assert.IsNotNull(await test.ValidateAsync("kids", Password));

        Assert.IsNull(await test.Logins.UpdateAsync(id, new SaveLoginRequest { Username = "kids", ProfileId = "profile-2", Password = "second-password" }, default));
        Assert.IsNull(await test.ValidateAsync("kids", Password));
        for (var i = 0; i < LoginGuard.Allowance * 2; i++)
            Assert.IsNotNull(await test.ValidateAsync("kids", "second-password", "192.0.2.9"));
    }

    [TestMethod]
    public async Task LastUsed_IsSavedAtMostEveryFewMinutes()
    {
        await using var test = await Setup.CreateAsync();
        await test.AddAsync("kids", "profile-2");
        Assert.IsNull((await test.Logins.ListAsync(default)).Single().LastUsedUtc);

        await test.ValidateAsync("kids", "wrong-password");
        Assert.IsNull((await test.Logins.ListAsync(default)).Single().LastUsedUtc, "Only a successful sign-in counts.");
        await test.ValidateAsync("kids", Password);
        var first = (await test.Logins.ListAsync(default)).Single().LastUsedUtc;
        Assert.IsNotNull(first);

        await test.ValidateAsync("kids", Password);
        Assert.AreEqual(first, (await test.Logins.ListAsync(default)).Single().LastUsedUtc);
        test.Time.Advance(TimeSpan.FromMinutes(6));
        await test.ValidateAsync("kids", Password);
        Assert.AreNotEqual(first, (await test.Logins.ListAsync(default)).Single().LastUsedUtc);
    }

    [TestMethod]
    public async Task Upgrade_KeepsAnExistingLoginUsable_AndDropsOldCategoryRows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection)
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options);
        await db.Database.GetService<IMigrator>().MigrateAsync("20261230153201_AddSharedGroups");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO profiles (profile_id, name, enabled, is_active, output_name, merge_mode, created_utc, updated_utc)
            VALUES ('p', 'p', 1, 1, 'p', 'replace', '2026-01-01', '2026-01-01');
            INSERT INTO endpoint_credentials (endpoint_credential_id, username, normalized_username, password_hash, enabled, auth_type, created_utc, updated_utc)
            VALUES ('c', 'tv', 'TV', 'hash', 0, 'password', '2026-01-01', '2026-01-01');
            INSERT INTO endpoint_access_bindings (endpoint_access_binding_id, endpoint_credential_id, enabled, created_utc, updated_utc)
            VALUES ('b', 'c', 0, '2026-01-01', '2026-01-01');
            PRAGMA foreign_keys = OFF;
            INSERT INTO profile_catalog_group_filters (profile_catalog_group_filter_id, profile_id, provider_group_id, decision, is_new, created_utc, updated_utc)
            VALUES ('f', 'p', 'gone', 'include', 0, '2026-01-01', '2026-01-01');
            PRAGMA foreign_keys = ON;
            """);

        await db.Database.MigrateAsync();

        Assert.IsTrue((await db.EndpointCredentials.SingleAsync()).Enabled);
        Assert.IsTrue((await db.EndpointAccessBindings.SingleAsync()).Enabled);
        Assert.AreEqual(0, await db.ProfileCatalogGroupFilters.CountAsync());
        var profile = await db.Profiles.SingleAsync();
        Assert.AreEqual((CatalogModes.All, CatalogModes.All), (profile.MoviesMode, profile.SeriesMode));
    }

    [TestMethod]
    public async Task TwoLoginsAtOnce_EachGetOnlyTheirOwnProfile()
    {
        await using var app = new App();
        using var client = app.CreateClient();
        await app.SeedAsync();

        for (var round = 0; round < 2; round++)
        {
            foreach (var (user, own, other, key, otherKey) in new[]
                     {
                         ("main", "Sports One", "Cartoon One", "keymain000000001", "keykids000000001"),
                         ("kids", "Cartoon One", "Sports One", "keykids000000001", "keymain000000001"),
                     })
            {
                var login = $"username={user}&password={Password}";
                var m3u = await client.GetStringAsync($"/m3u/m3undle.m3u?{login}");
                StringAssert.Contains(m3u, own);
                Assert.DoesNotContain(other, m3u);

                using var streams = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?{login}&action=get_live_streams"));
                Assert.AreEqual(own, streams.RootElement.EnumerateArray().Single().GetProperty("name").GetString());
                var streamId = streams.RootElement[0].GetProperty("stream_id").ToString();

                Assert.AreEqual(HttpStatusCode.NotFound, await app.StatusAsync(client, $"/live/{otherKey}?{login}"), "Another profile's stream address.");
                Assert.AreNotEqual(HttpStatusCode.NotFound, await app.StatusAsync(client, $"/live/{key}?{login}"));
                var otherUser = user == "main" ? "kids" : "main";
                Assert.AreEqual(HttpStatusCode.NotFound, await app.StatusAsync(client, $"/live/{otherUser}/{Password}/{streamId}.ts"), "Another profile's Xtream ID.");
                Assert.AreNotEqual(HttpStatusCode.NotFound, await app.StatusAsync(client, $"/live/{user}/{Password}/{streamId}.ts"));
            }
        }

        // What the active profile is makes no difference to a login that names one, and disabling a login leaves the others alone.
        await app.UseDbAsync(async db =>
        {
            await db.Profiles.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, false));
            await db.Profiles.Where(x => x.ProfileId == "profile-2").ExecuteUpdateAsync(s => s.SetProperty(x => x.IsActive, true));
            await db.EndpointCredentials.Where(x => x.Username == "kids").ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false));
        });
        StringAssert.Contains(await client.GetStringAsync($"/m3u/m3undle.m3u?username=main&password={Password}"), "Sports One");
        Assert.AreEqual(HttpStatusCode.Unauthorized, await app.StatusAsync(client, $"/m3u/m3undle.m3u?username=kids&password={Password}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, await app.StatusAsync(client, "/m3u/m3undle.m3u"));

        // A disabled profile stops its login instead of handing it the active one.
        await app.UseDbAsync(db => db.Profiles.Where(x => x.ProfileId == "profile-1").ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false)));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, await app.StatusAsync(client, $"/m3u/m3undle.m3u?username=main&password={Password}"));
    }

    [TestMethod]
    public async Task StreamLimit_RefusesOneDeviceTooMany_AndFollowsTheDefaultUnlessTheLoginHasItsOwn()
    {
        await using var app = new App();
        using var client = app.CreateClient();
        await app.SeedAsync();
        await app.SetLimitsAsync(defaultLimit: 1, kids: 0);
        string Live(string user) => $"/live/{(user == "main" ? "keymain000000001" : "keykids000000001")}?username={user}&password={Password}";

        await using (var first = await app.WatchAsync(client, Live("main")))
        {
            Assert.AreEqual(HttpStatusCode.OK, first.Status);
            await using (var second = await app.WatchAsync(client, Live("main")))
                Assert.AreEqual(HttpStatusCode.TooManyRequests, second.Status);
            await using (var movie = await app.WatchAsync(client, Live("main").Replace("/live/", "/movie/")))
                Assert.AreEqual(HttpStatusCode.TooManyRequests, movie.Status);
            await using (var tuner = await app.WatchAsync(client, Live("main").Replace("/live/", "/hdhr/tune/")))
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tuner.Status);

            await using var kids = await app.WatchAsync(client, Live("kids"));
            await using var kids2 = await app.WatchAsync(client, Live("kids"));
            Assert.AreEqual((HttpStatusCode.OK, HttpStatusCode.OK), (kids.Status, kids2.Status), "0 is unlimited, whatever the default is.");

            using var account = JsonDocument.Parse(await client.GetStringAsync($"/player_api.php?username=main&password={Password}"));
            var info = account.RootElement.GetProperty("user_info");
            Assert.AreEqual(("1", "1"), (info.GetProperty("active_cons").GetString(), info.GetProperty("max_connections").GetString()));

            var logins = await app.LoginsAsync();
            var main = logins.Single(x => x.Username == "main");
            Assert.AreEqual("Sports One", main.ActiveStreams.Single().Title);
            Assert.IsNotNull(main.LastRefusal);
            Assert.AreEqual("Xtream", main.LastEndpoint);
            Assert.HasCount(2, logins.Single(x => x.Username == "kids").ActiveStreams);
        }

        await using var next = await app.WatchAsync(client, Live("main"));
        Assert.AreEqual(HttpStatusCode.OK, next.Status, "The place is free once the first device stops.");
    }

    [TestMethod]
    public async Task StreamLimits_AreValidated_AndTheSettingsApiKeepsTheDefaultItIsNotGiven()
    {
        await using var test = await Setup.CreateAsync();
        var request = Request("kids");
        request.MaxStreams = -1;
        Assert.IsNotNull((await test.Logins.CreateAsync(request, default)).Error);
        await test.AddAsync("main", "profile-1");

        Assert.IsTrue((await test.UseSettingsAsync(s => s.UpdateAsync(new UpdateEndpointSecurityCommand(true, null, null, null, null, true, 3), default))).Succeeded);
        Assert.IsFalse((await test.UseSettingsAsync(s => s.UpdateAsync(new UpdateEndpointSecurityCommand(true, null, null, null, null, true, -1), default))).Succeeded);
        var kept = await test.UseSettingsAsync(s => s.UpdateAsync(new UpdateEndpointSecurityCommand(true, null, null, null, null, true), default));
        Assert.AreEqual(3, kept.Settings.DefaultMaxStreams);
        Assert.AreEqual(3, (await test.ValidateAsync("main", Password))!.MaxStreams);
        var login = (await test.Logins.ListAsync(default)).Single();
        Assert.AreEqual((null, 3, "M3U playlist", "192.0.2.1"), (login.MaxStreams, login.StreamLimit, login.LastEndpoint, login.LastAddress));
    }

    private static SaveLoginRequest Request(string username, string? password = Password, string? profileId = "profile-1") =>
        new() { Username = username, Password = password, ProfileId = profileId };

    private static Profile NewProfile(string id, bool active) => new()
    {
        ProfileId = id, Name = id, Enabled = true, IsActive = active, OutputName = id, MergeMode = "replace",
        CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
    };

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Setup(SqliteConnection connection, ServiceProvider services) : IAsyncDisposable
    {
        public ManualTime Time { get; } = new();
        public LoginGuard Guard => field ??= new(Time);
        public LoginActivity Activity => field ??= new(Time);
        public LoginService Logins => field ??= new(services.GetRequiredService<IServiceScopeFactory>(), Activity);

        public static async Task<Setup> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection().AddDbContext<ApplicationDbContext>(x => x.UseSqlite(connection)).BuildServiceProvider();
            var test = new Setup(connection, services);
            await using var db = test.CreateDb();
            await db.Database.EnsureCreatedAsync();
            db.Profiles.AddRange(NewProfile("profile-1", active: true), NewProfile("profile-2", active: false));
            await db.SaveChangesAsync();
            return test;
        }

        public ApplicationDbContext CreateDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

        public async Task<string> AddAsync(string username, string profileId)
        {
            var (id, error) = await Logins.CreateAsync(Request(username, profileId: profileId), default);
            Assert.IsNull(error);
            return id!;
        }

        public async Task<string> LoginIdAsync(string username) => (await Logins.ListAsync(default)).Single(x => x.Username == username).LoginId;

        public async Task<AccessCredential?> ValidateAsync(string username, string password, string address = "192.0.2.1")
        {
            await using var db = CreateDb();
            return await new DbCredentialValidator(db, Guard, Activity, NullLogger<DbCredentialValidator>.Instance).ValidateAsync(username, password, new LoginUse(address, "TestPlayer/1.0", "M3U playlist"), default);
        }

        public async Task<EndpointSecurityUpdateResult> UseSettingsAsync(Func<EndpointSecurityService, Task<EndpointSecurityUpdateResult>> action)
        {
            await using var db = CreateDb();
            return await action(new EndpointSecurityService(db));
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>A device that keeps reading until it is disposed.</summary>
    internal sealed class Watching : IAsyncDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reading;

        public Watching(HttpResponseMessage response)
        {
            _response = response;
            _reading = Task.Run(async () =>
            {
                try { await (await response.Content.ReadAsStreamAsync(_stop.Token)).CopyToAsync(System.IO.Stream.Null, _stop.Token); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException) { }
            });
        }

        public HttpStatusCode Status => _response.StatusCode;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _reading;
            _response.Dispose();
            _stop.Dispose();
        }
    }

    private sealed class EndlessStream : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pipe = new System.IO.Pipelines.Pipe();
            var packets = new byte[188 * 100];
            for (var i = 0; i < packets.Length; i += 188)
                (packets[i], packets[i + 1], packets[i + 3]) = (0x47, 0x01, 0x10);
            _ = Task.Run(async () =>
            {
                while (!(await pipe.Writer.WriteAsync(packets)).IsCompleted)
                    await Task.Delay(20);
                await pipe.Writer.CompleteAsync();
            }, CancellationToken.None);
            var content = new StreamContent(pipe.Reader.AsStream());
            content.Headers.ContentType = new("video/mp2t");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    internal sealed class App(int? playbackPort = null, string? trustedNetworks = null) : WebApplicationFactory<Program>, IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), $"m3undle-logins-{Guid.NewGuid():N}");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            Directory.CreateDirectory(_directory);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["M3Undle:Paths:DataDirectory"] = _directory,
                ["M3Undle:ReverseProxy:TrustedNetworks"] = trustedNetworks,
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RunWithoutPasswords();
                services.Remove(services.Single(x => x.ServiceType == typeof(DbContextOptions<ApplicationDbContext>)));
                services.AddDbContext<ApplicationDbContext>(x => x.UseSqlite(WebApplicationFactoryTestCleanup.CreateSqliteConnectionString(_directory)));
                services.AddHttpClient("stream-relay").ConfigurePrimaryHttpMessageHandler(() => new EndlessStream());
                services.AddSingleton(new PlaybackPort(playbackPort));
            });
        }

        public async Task SeedAsync()
        {
            await UseDbAsync(async db =>
            {
                db.Profiles.AddRange(NewProfile("profile-1", active: true), NewProfile("profile-2", active: false));
                await AddLineupAsync(db, "profile-1", "keymain000000001", "Sports One");
                await AddLineupAsync(db, "profile-2", "keykids000000001", "Cartoon One");
                await db.SaveChangesAsync();
            });
            await using var scope = Services.CreateAsyncScope();
            var logins = scope.ServiceProvider.GetRequiredService<LoginService>();
            Assert.IsNull((await logins.CreateAsync(Request("main"), default)).Error);
            Assert.IsNull((await logins.CreateAsync(Request("kids", profileId: "profile-2"), default)).Error);
            var result = await scope.ServiceProvider.GetRequiredService<IEndpointSecurityService>()
                .UpdateAsync(new UpdateEndpointSecurityCommand(true, null, null, null, null, true), default);
            Assert.IsTrue(result.Succeeded, result.Error);
        }

        private async Task AddLineupAsync(ApplicationDbContext db, string profileId, string key, string name)
        {
            var index = Path.Combine(_directory, $"{profileId}.ndjson");
            var guide = Path.Combine(_directory, $"{profileId}.xml");
            await File.WriteAllTextAsync(guide, "<?xml version=\"1.0\" encoding=\"utf-8\"?><tv></tv>");
            await ChannelIndexStore.WriteAsync(index, ChannelIndexStore.GetIdxPath(index),
                [new ChannelIndexEntry(key, name, null, name, null, "Group", 1, $"{profileId}-channel", $"http://provider.example.invalid/live/u/p/{name[^1]}.ts", "provider-1")], default);
            db.Snapshots.Add(new Snapshot
            {
                SnapshotId = Guid.NewGuid().ToString(), ProfileId = profileId, Status = "active", CreatedUtc = DateTime.UtcNow,
                ChannelIndexPath = index, XmltvPath = guide, ChannelCountPublished = 1, LiveChannelCount = 1,
            });
        }

        /// <summary>Gives both profiles a provider that plays, and sets the limits.</summary>
        public async Task SetLimitsAsync(int defaultLimit, int? kids)
        {
            await UseDbAsync(async db =>
            {
                db.Providers.Add(new Provider
                {
                    ProviderId = "provider-1", Name = "Provider", Enabled = true, PlaylistUrl = "http://provider.example.invalid/list.m3u",
                    TimeoutSeconds = 30, CleanRelayMode = "off", CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow,
                });
                db.ProfileProviders.AddRange(
                    new ProfileProvider { ProfileId = "profile-1", ProviderId = "provider-1", Priority = 1, Enabled = true },
                    new ProfileProvider { ProfileId = "profile-2", ProviderId = "provider-1", Priority = 1, Enabled = true });
                await db.SaveChangesAsync();
                await db.SiteSettings.ExecuteUpdateAsync(s => s.SetProperty(x => x.LoginMaxStreams, defaultLimit));
                await db.EndpointCredentials.Where(x => x.Username == "kids").ExecuteUpdateAsync(s => s.SetProperty(x => x.MaxStreams, kids));
            });
        }

        public async Task<List<LoginDto>> LoginsAsync()
        {
            await using var scope = Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LoginService>().ListAsync(default);
        }

        internal async Task<Watching> WatchAsync(HttpClient client, string url) =>
            new(await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead));

        public async Task UseDbAsync(Func<ApplicationDbContext, Task> action)
        {
            await using var scope = Services.CreateAsyncScope();
            await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
        }

        public async Task<HttpStatusCode> StatusAsync(HttpClient client, string url)
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            await WebApplicationFactoryTestCleanup.DeleteDirectoryWhenUnlockedAsync(_directory);
        }
    }
}
