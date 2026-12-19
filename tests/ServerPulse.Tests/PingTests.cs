using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class PingTests
{
    [Theory]
    [InlineData("192.168.1.1", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("100.100.1.1", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("1.1.1.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("2606:4700::1111", false)]
    public void OnlyLocalAndKnownResolverAddressesAreAllowed(string address, bool allowed) =>
        Assert.Equal(allowed, PingPolicy.IsAllowed(IPAddress.Parse(address), allowAny: false));

    [Fact]
    public void AnyAddressSettingStillBlocksLoopback()
    {
        Assert.True(PingPolicy.IsAllowed(IPAddress.Parse("93.184.216.34"), allowAny: true));
        Assert.False(PingPolicy.IsAllowed(IPAddress.Loopback, allowAny: true));
    }

    [Fact]
    public void TargetListValidatesAndPersists()
    {
        var path = Path.Combine(Path.GetTempPath(), "sp-ping-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var targets = new PingTargets(path);
            Assert.Null(targets.Add("Router", "192.168.1.1", out var router));
            Assert.NotNull(targets.Add("Again", "192.168.1.1", out _));
            Assert.NotNull(targets.Add("", "192.168.1.2", out _));
            Assert.NotNull(targets.Add("Bad", "not a host!", out _));
            for (var i = 0; i < PingPolicy.MaxTargets - 1; i++)
                Assert.Null(targets.Add($"N{i}", $"10.0.0.{i + 1}", out _));
            Assert.NotNull(targets.Add("Too many", "10.9.9.9", out _));

            var reloaded = new PingTargets(path);
            Assert.Equal(PingPolicy.MaxTargets, reloaded.All.Count);
            Assert.True(reloaded.Remove(router!.Id));
            Assert.False(reloaded.Remove(router.Id));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class Recorder : IAlertNotifier
    {
        public List<AlertTransition> Sent { get; } = [];
        public void Enqueue(AlertTransition transition) => Sent.Add(transition);
    }

    [Fact]
    public async Task UnreachableTargetRaisesOneAlertAfterThreeFailedChecks()
    {
        var targets = new PingTargets(null);
        Assert.Null(targets.Add("Nothing", "10.255.255.253", out var target));
        var notifier = new Recorder();
        var worker = new PingWorker(targets, new PingOptions(), new FakeTimeProvider(DateTimeOffset.Parse("2026-12-19T00:00:00Z")), notifier,
            NullLogger<PingWorker>.Instance) { Rounds = 1, TimeoutMilliseconds = 150 };

        await worker.CheckAllAsync(CancellationToken.None);
        await worker.CheckAllAsync(CancellationToken.None);
        Assert.Empty(notifier.Sent);
        await worker.CheckAllAsync(CancellationToken.None);
        await worker.CheckAllAsync(CancellationToken.None);

        var state = worker.States().Single();
        Assert.Equal(target!.Id, state.Id);
        Assert.False(state.Up);
        Assert.Equal(100, state.LossPercent);
        Assert.NotNull(state.DownSinceUtc);
        var alert = Assert.Single(notifier.Sent);
        Assert.Equal("raised", alert.Action);
        Assert.Equal("pingDown", alert.Alert.Type);
    }

    [Fact]
    public async Task AdministratorsManageTargetsAndViewersSeeThem()
    {
        using var factory = new HubFactory();
        using var admin = factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
        using var rejected = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/ping", new { name = "Web", address = "93.184.216.34" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var added = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/ping", new { name = "Router", address = "192.168.1.1" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var id = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/ping");
        Assert.Equal("Router", list.EnumerateArray().Single().GetProperty("name").GetString());

        using var anonymous = factory.CookieClient();
        using var forbidden = await anonymous.SendJsonAsync(HttpMethod.Post, "/api/admin/ping", new { name = "X", address = "10.0.0.1" });
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);

        using var removed = await admin.SendJsonAsync(HttpMethod.Delete, $"/api/admin/ping/{id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/ping")).EnumerateArray());
    }
}
