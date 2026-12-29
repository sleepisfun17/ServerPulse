using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

internal static class Http
{
    public static async Task<HttpResponseMessage> SendJsonAsync(this HttpClient client, HttpMethod method, string path, object? body = null,
        bool header = true)
    {
        using var request = new HttpRequestMessage(method, path);
        if (header)
            request.Headers.Add("X-ServerPulse-Request", "1");
        if (body is not null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    public static HttpClient CookieClient(this HubFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });
}

public sealed class AccessTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly HubFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private string SetupCode() => File.ReadAllText(Path.Combine(_factory.DataDirectory, "setup-code.txt")).Trim();

    private async Task<HttpClient> SignedInAdminAsync()
    {
        var client = _factory.CookieClient();
        using var response = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code = SetupCode(), name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    [Fact]
    public async Task AChangedPasswordSignsOutEveryOtherSession()
    {
        using var first = await SignedInAdminAsync();
        using var second = _factory.CookieClient();
        using var login = await second.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var change = await first.SendJsonAsync(HttpMethod.Put, "/api/admin/users/boss/password", new { newPassword = "another long password" });
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/admin/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/admin/manage")).StatusCode);

        using var own = await first.SendJsonAsync(HttpMethod.Post, "/api/auth/password",
            new { currentPassword = "another long password", newPassword = Password });
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/admin/manage")).StatusCode);
    }

    [Fact]
    public async Task OnlyAdministratorsGetTheInstallCodeAndAgentSetup()
    {
        using var admin = await SignedInAdminAsync();
        using var add = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/users", new { name = "guest", password = "guest password", role = "viewer" });
        using var viewer = _factory.CookieClient();
        using var login = await viewer.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "guest", password = "guest password" });
        using var anonymous = _factory.CookieClient();

        // The test Hub has no certificate of its own, so it starts without a code.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/install-code")).StatusCode);
        _factory.Services.GetRequiredService<CurrentInstallCode>().Value = "SP1.secret";

        using var reply = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/install-code");
        Assert.Equal("SP1.secret", (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        Assert.True(reply.Headers.CacheControl!.NoStore);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/install-code", header: false)).StatusCode);
        Assert.DoesNotContain("SP1.secret", await admin.GetStringAsync("/api/admin/manage"));

        foreach (var path in new[] { "/api/admin/install-code", "/api/admin/agent-setup" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.SendJsonAsync(HttpMethod.Post, path)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendJsonAsync(HttpMethod.Post, path)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/agent-setup")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/agent-setup")).StatusCode);
    }

    [Fact]
    public async Task AnExistingOpenHubStaysOpenAfterAnUpdate()
    {
        using var client = _factory.CookieClient();
        var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state");
        Assert.True(state.GetProperty("setupRequired").GetBoolean());
        Assert.False(state.GetProperty("signedIn").GetBoolean());
        Assert.False(state.GetProperty("requireViewerLogin").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/nodes")).StatusCode);
    }

    [Fact]
    public async Task ANewHubNeedsASignInAndCanStillBeSetUp()
    {
        using var factory = new HubFactory(newInstall: true);
        using var client = factory.CookieClient();
        var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state");
        Assert.True(state.GetProperty("setupRequired").GetBoolean());
        Assert.True(state.GetProperty("requireViewerLogin").GetBoolean());
        foreach (var path in new[] { "/api/nodes", "/api/stream", "/api/ping", "/api/connect", "/api/version", "/api/nodes/NODE-A/history" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);

        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/nodes")).StatusCode);
        using var other = factory.CookieClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/nodes")).StatusCode);
    }

    [Theory]
    [InlineData("""{"version":1,"requireViewerLogin":false,"users":[]}""", false)]
    [InlineData("""{"version":1,"requireViewerLogin":true,"users":[]}""", true)]
    [InlineData("""{"version":1,"users":[]}""", true)]
    [InlineData(null, true)]
    public void TheSavedViewingChoiceIsKeptAndNoChoiceMeansASignIn(string? saved, bool required)
    {
        var path = Path.Combine(_factory.DataDirectory, "users-choice.json");
        Directory.CreateDirectory(_factory.DataDirectory);
        if (saved is not null)
            File.WriteAllText(path, saved);
        Assert.Equal(required, new UserStore(path).RequireViewerLogin);

        // Creating an account saves the file; the choice must survive that and a restart.
        new UserStore(path).Add("boss", Password, UserStore.Admin);
        Assert.Equal(required, new UserStore(path).RequireViewerLogin);
    }

    [Fact]
    public async Task SetupNeedsTheCodeAndWorksOnlyOnce()
    {
        using var client = _factory.CookieClient();
        using var wrong = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code = "AAAA-AAAA-AAAA", name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var weak = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code = SetupCode(), name = "boss", password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        using var good = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code = SetupCode().ToLowerInvariant(), name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.False(File.Exists(Path.Combine(_factory.DataDirectory, "setup-code.txt")));

        using var again = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code = "AAAA-AAAA-AAAA", name = "other", password = Password });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/auth/state");
        Assert.True(state.GetProperty("signedIn").GetBoolean());
        Assert.Equal("admin", state.GetProperty("role").GetString());
        Assert.False(state.GetProperty("setupRequired").GetBoolean());
    }

    [Fact]
    public async Task ChangingRequestsNeedTheCustomHeader()
    {
        using var client = _factory.CookieClient();
        using var response = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup",
            new { code = SetupCode(), name = "boss", password = Password }, header: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task LoginIsRateLimited()
    {
        using var admin = await SignedInAdminAsync();
        using var client = _factory.CookieClient();
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
        {
            using var wrong = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "boss", password = "wrong password" });
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        using var blocked = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "boss", password = Password });
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task GuessesSentAtTheSameTimeAreLimitedToo()
    {
        using var admin = await SignedInAdminAsync();
        using var client = _factory.CookieClient();
        var codes = await Task.WhenAll(Enumerable.Range(0, 40).Select(number => Task.Run(async () =>
        {
            using var response = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "boss", password = "wrong password " + number });
            return response.StatusCode;
        })));
        Assert.Equal(LoginThrottle.MaxFailures, codes.Count(code => code == HttpStatusCode.Unauthorized));
        Assert.Equal(40 - LoginThrottle.MaxFailures, codes.Count(code => code == HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public void ARightPasswordClearsTheCountAndOldFailuresExpire()
    {
        var clock = new FakeTimeProvider();
        var throttle = new LoginThrottle(clock);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            Assert.True(throttle.TryBegin("address", "user:boss"));
            throttle.Succeed("address", "user:boss");
        }
        for (var attempt = 0; attempt < LoginThrottle.MaxFailures; attempt++)
            Assert.True(throttle.TryBegin("address", "user:boss"));
        Assert.False(throttle.TryBegin("elsewhere", "user:boss"));
        Assert.True(throttle.TryBegin("elsewhere", "user:guest"));
        clock.Advance(LoginThrottle.Window + TimeSpan.FromSeconds(1));
        Assert.True(throttle.TryBegin("address", "user:boss"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOpenStreamEndsWhenItsViewerMayNoLongerLook(bool removeAccount)
    {
        using var admin = await SignedInAdminAsync();
        using var viewer = _factory.CookieClient();
        if (removeAccount)
        {
            using var add = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/users", new { name = "guest", password = "guest password", role = "viewer" });
            add.EnsureSuccessStatusCode();
            using var login = await viewer.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "guest", password = "guest password" });
            login.EnsureSuccessStatusCode();
            _factory.Services.GetRequiredService<UserStore>().SetRequireViewerLogin(true);
        }
        using var stream = await viewer.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
        using var ownStream = await admin.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync());
        using var ownReader = new StreamReader(await ownStream.Content.ReadAsStreamAsync());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await reader.ReadLineAsync(limit.Token) != "event: snapshot") { }

        if (removeAccount)
        {
            using var remove = await admin.SendJsonAsync(HttpMethod.Delete, "/api/admin/users/guest");
            remove.EnsureSuccessStatusCode();
        }
        else
            _factory.Services.GetRequiredService<UserStore>().SetRequireViewerLogin(true);
        using var agent = _factory.CreateClient();
        agent.DefaultRequestHeaders.Add("X-Api-Key", HubFactory.ApiKey);
        using var report = await agent.PostAsync("/api/ingest", new StringContent(TestData.Json(TestData.Sample()), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NoContent, report.StatusCode);

        Assert.DoesNotContain("event: sample", await reader.ReadToEndAsync(limit.Token));
        // The administrator is still allowed and gets the report.
        while (await ownReader.ReadLineAsync(limit.Token) is var line && line != "event: sample")
            Assert.NotNull(line);
    }

    [Fact]
    public async Task ViewerLoginCanBeRequiredAndViewersCannotManage()
    {
        using var admin = await SignedInAdminAsync();
        using var add = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/users", new { name = "guest", password = "guest password", role = "viewer" });
        Assert.Equal(HttpStatusCode.NoContent, add.StatusCode);
        using var mode = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/settings/view-mode", new { requireViewerLogin = true });
        Assert.Equal(HttpStatusCode.NoContent, mode.StatusCode);

        using var anonymous = _factory.CookieClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/stream")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/manage")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/")).StatusCode);

        using var viewer = _factory.CookieClient();
        using var login = await viewer.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "GUEST", password = "guest password" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/nodes")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/admin/manage")).StatusCode);
        using var tryAdd = await viewer.SendJsonAsync(HttpMethod.Post, "/api/admin/users", new { name = "x", password = "another password", role = "admin" });
        Assert.Equal(HttpStatusCode.Forbidden, tryAdd.StatusCode);

        // Agents never use the dashboard login.
        using var agent = _factory.CookieClient();
        using var ingest = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent(TestData.Json(TestData.Sample()), Encoding.UTF8, "application/json")
        };
        ingest.Headers.Add("X-Api-Key", HubFactory.ApiKey);
        Assert.Equal(HttpStatusCode.NoContent, (await agent.SendAsync(ingest)).StatusCode);
    }

    [Fact]
    public async Task RemovedAccountsStopWorkingAndTheLastAdminStays()
    {
        using var admin = await SignedInAdminAsync();
        await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/users", new { name = "guest", password = "guest password", role = "viewer" });
        using var viewer = _factory.CookieClient();
        await viewer.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "guest", password = "guest password" });
        Assert.True((await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state")).GetProperty("signedIn").GetBoolean());

        using var remove = await admin.SendJsonAsync(HttpMethod.Delete, "/api/admin/users/guest");
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        Assert.False((await viewer.GetFromJsonAsync<JsonElement>("/api/auth/state")).GetProperty("signedIn").GetBoolean());

        using var last = await admin.SendJsonAsync(HttpMethod.Delete, "/api/admin/users/boss");
        Assert.Equal(HttpStatusCode.BadRequest, last.StatusCode);
    }

    [Fact]
    public async Task OwnPasswordCanBeChanged()
    {
        using var admin = await SignedInAdminAsync();
        using var wrong = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/password", new { currentPassword = "nope nope nope", newPassword = "a brand new password" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using var changed = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/password", new { currentPassword = Password, newPassword = "a brand new password" });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        using var fresh = _factory.CookieClient();
        using var login = await fresh.SendJsonAsync(HttpMethod.Post, "/api/auth/login", new { name = "boss", password = "a brand new password" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    [Fact]
    public void PasswordsAreHashedWithSaltAndVerified()
    {
        var first = UserStore.HashPassword("a long enough password");
        var second = UserStore.HashPassword("a long enough password");
        Assert.NotEqual(first, second);
        Assert.StartsWith("pbkdf2-sha256$", first);
        Assert.True(UserStore.VerifyHash("a long enough password", first));
        Assert.False(UserStore.VerifyHash("another password!!", first));
        Assert.False(UserStore.VerifyHash("anything", "garbage"));
    }

    [Fact]
    public void AnOldHashIsRenewedAtTheNextSignIn()
    {
        var path = Path.Combine(_factory.DataDirectory, "users-old.json");
        Directory.CreateDirectory(_factory.DataDirectory);
        var salt = new byte[16];
        var hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Password), salt, 210_000, System.Security.Cryptography.HashAlgorithmName.SHA256, 32);
        var old = $"pbkdf2-sha256$210000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
        File.WriteAllText(path, JsonSerializer.Serialize(new { version = 1, requireViewerLogin = true, users = new[] { new { name = "boss", role = "admin", hash = old } } }));

        var store = new UserStore(path);
        Assert.Null(store.Verify("boss", "a wrong password"));
        Assert.Contains("$210000$", File.ReadAllText(path));
        Assert.NotNull(store.Verify("boss", Password));
        Assert.Contains("$600000$", File.ReadAllText(path));
        Assert.NotNull(new UserStore(path).Verify("boss", Password));
    }

    [Fact]
    public void UsersAreSavedAndResetAdminsRemovesOnlyAdmins()
    {
        var path = Path.Combine(_factory.DataDirectory, "users-unit.json");
        var store = new UserStore(path);
        Assert.Null(store.Add("boss", Password, UserStore.Admin));
        Assert.Null(store.Add("guest", "guest password", UserStore.Viewer));
        Assert.NotNull(store.Add("BOSS", Password, UserStore.Viewer));
        Assert.NotNull(store.Add("bad name", Password, UserStore.Viewer));

        var reloaded = new UserStore(path);
        Assert.True(reloaded.HasAdmin);
        Assert.NotNull(reloaded.Verify("boss", Password));
        Assert.Null(reloaded.Verify("boss", "wrong"));
        Assert.Equal(1, UserStore.ResetAdmins(path));
        var afterReset = new UserStore(path);
        Assert.False(afterReset.HasAdmin);
        Assert.Equal("viewer", afterReset.RoleOf("guest"));
    }
}