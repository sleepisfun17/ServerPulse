extern alias AgentApp;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentApp::ServerPulse.Agent;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class WakeOnLanTests
{
    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AA:BB:CC:DD:EE:FF")]
    [InlineData("AA-BB-CC-DD-EE-FF", "AA:BB:CC:DD:EE:FF")]
    [InlineData("aabb.ccdd.eeff", "AA:BB:CC:DD:EE:FF")]
    [InlineData("0123456789ab", "01:23:45:67:89:AB")]
    [InlineData("00:00:00:00:00:00", null)]
    [InlineData("FF:FF:FF:FF:FF:FF", null)]
    [InlineData("AA:BB:CC:DD:EE", null)]
    [InlineData("GG:BB:CC:DD:EE:FF", null)]
    [InlineData("", null)]
    public void NormalizeMacValidatesAndFormats(string input, string? expected) =>
        Assert.Equal(expected, WolPolicy.NormalizeMac(input));

    [Fact]
    public void MagicPacketHasSixHeaderBytesAndSixteenMacCopies()
    {
        var packet = WolPolicy.BuildMagicPacket("01:23:45:67:89:AB");
        Assert.Equal(102, packet.Length);
        Assert.All(packet[..6], b => Assert.Equal(0xFF, b));
        byte[] expectedMac = [0x01, 0x23, 0x45, 0x67, 0x89, 0xAB];
        for (var i = 0; i < 16; i++)
            Assert.Equal(expectedMac, packet[(6 + i * 6)..(12 + i * 6)]);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("192.168.1.255", true)]
    [InlineData("10.0.0.255", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("not-an-ip", false)]
    public void BroadcastPolicyAllowsOnlyLanOrLimitedBroadcast(string? broadcast, bool valid) =>
        Assert.Equal(valid, WolPolicy.IsValidBroadcast(broadcast, allowAny: false));

    [Fact]
    public async Task MacAddressesNeedSchemaSixAndStepDownForOlderHubs()
    {
        var sample = TestData.Sample("OFFICE-PC-01", schemaVersion: 6) with
        {
            Cpu = new CpuMetrics(20, 8, 45.0),
            System = new SystemFacts("3.10.0", ["192.168.1.20"], DateTimeOffset.Parse("2027-01-01T00:00:00Z"), null,
                MacAddresses: ["AA:BB:CC:DD:EE:FF"])
        };

        static ValueTask<MetricSample?> Read(MetricSample value) =>
            MetricJson.ReadIngestAsync(new MemoryStream(Encoding.UTF8.GetBytes(TestData.Json(value))), CancellationToken.None);

        Assert.Null(MetricValidation.Validate(sample));
        Assert.Equal(["AA:BB:CC:DD:EE:FF"], (await Read(sample))!.System!.MacAddresses!);
        Assert.NotNull(MetricValidation.Validate(sample with { SchemaVersion = 5 }));
        await Assert.ThrowsAsync<JsonException>(async () => await Read(sample with { SchemaVersion = 5 }));

        var v5 = MetricJson.ToVersionFive(sample);
        Assert.Null(MetricValidation.Validate(v5));
        Assert.DoesNotContain("macAddresses", TestData.Json(v5));
        Assert.Contains("powerWatts", TestData.Json(v5));

        var v4 = MetricJson.ToVersionFour(sample);
        Assert.Null(MetricValidation.Validate(v4));
        Assert.DoesNotContain("macAddresses", TestData.Json(v4));
        Assert.DoesNotContain("powerWatts", TestData.Json(v4));

        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2027-01-02T00:00:00Z"));
        var hubVersion = 5;
        List<int> sent = [];
        var sender = new SampleSender((s, _) =>
        {
            sent.Add(s.SchemaVersion);
            return Task.FromResult(s.SchemaVersion > hubVersion ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent);
        }, clock, NullLogger.Instance);

        Assert.Equal(HttpStatusCode.NoContent, await sender.SendAsync(sample, default));
        Assert.Equal(HttpStatusCode.NoContent, await sender.SendAsync(sample, default));
        Assert.Equal([6, 5, 5], sent);

        hubVersion = 6;
        clock.Advance(SampleSender.RetryAfter);
        Assert.Equal(HttpStatusCode.NoContent, await sender.SendAsync(sample, default));
        Assert.Equal([6, 5, 5, 6], sent);
    }

    private sealed class FakeWolSender : IWolSender
    {
        public List<(string Mac, string? Broadcast, int Port)> Sent { get; } = [];
        public Task SendAsync(string normalizedMac, string? broadcast, int port, CancellationToken cancellationToken)
        {
            Sent.Add((normalizedMac, broadcast, port));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task HubAutoLearnsAgentMacAndSupportsAgentAndAgentlessWake()
    {
        var fakeSender = new FakeWolSender();
        using var baseFactory = new HubFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IWolSender>(fakeSender)));

        using var agent = factory.CreateClient();
        var sample = TestData.Sample("NODE-A", schemaVersion: 6) with
        {
            System = new SystemFacts("3.10.0", ["192.168.1.20"], DateTimeOffset.Parse("2027-01-01T00:00:00Z"), null,
                MacAddresses: ["AA:BB:CC:DD:EE:01"])
        };
        using var ingest = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent(TestData.Json(sample), Encoding.UTF8, "application/json")
        };
        ingest.Headers.Add("X-Api-Key", HubFactory.ApiKey);
        using var ingestResponse = await agent.SendAsync(ingest);
        Assert.Equal(HttpStatusCode.NoContent, ingestResponse.StatusCode);

        // NodeStatus reports canWake=true after auto-learning MAC.
        using var nodesDoc = JsonDocument.Parse(await agent.GetStringAsync("/api/nodes"));
        Assert.True(nodesDoc.RootElement[0].GetProperty("canWake").GetBoolean());

        // Anonymous callers cannot wake or manage WoL devices.
        using var anonWake = new HttpRequestMessage(HttpMethod.Post, "/api/admin/machines/NODE-A/wake");
        anonWake.Headers.Add(AdminApi.RequestHeader, "1");
        using var anonReply = await agent.SendAsync(anonWake);
        Assert.Equal(HttpStatusCode.Unauthorized, anonReply.StatusCode);

        // Set up administrator session.
        using var admin = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var code = File.ReadAllText(Path.Combine(baseFactory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        Assert.Equal(HttpStatusCode.OK, setup.StatusCode);

        // Wake the Agent computer using its auto-learned MAC.
        using var wakeNode = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/NODE-A/wake", null);
        Assert.Equal(HttpStatusCode.NoContent, wakeNode.StatusCode);
        Assert.Single(fakeSender.Sent);
        Assert.Equal(("AA:BB:CC:DD:EE:01", null, 9), fakeSender.Sent[0]);

        // Immediate second wake hits cooldown (429).
        using var wakeAgain = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/NODE-A/wake", null);
        Assert.Equal(HttpStatusCode.TooManyRequests, wakeAgain.StatusCode);

        // Manual MAC override is kept even if Agent reports another MAC.
        using var overrideWol = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NODE-A/wol",
            new { mac = "11-22-33-44-55-66", broadcast = "192.168.1.255" });
        Assert.Equal(HttpStatusCode.NoContent, overrideWol.StatusCode);

        // Add an agentless Wake-on-LAN device.
        using var addDevice = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/wol",
            new { name = "Household PC", mac = "aa:bb:cc:dd:ee:02", address = "192.168.1.50", broadcast = "192.168.1.255" });
        Assert.Equal(HttpStatusCode.Created, addDevice.StatusCode);
        using var createdDoc = JsonDocument.Parse(await addDevice.Content.ReadAsStringAsync());
        var deviceId = createdDoc.RootElement.GetProperty("id").GetString()!;
        Assert.Equal("AA:BB:CC:DD:EE:02", createdDoc.RootElement.GetProperty("mac").GetString());

        // Duplicate MAC is rejected.
        using var dupDevice = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/wol",
            new { name = "Duplicate", mac = "AA-BB-CC-DD-EE-02" });
        Assert.Equal(HttpStatusCode.BadRequest, dupDevice.StatusCode);

        // Public IP address is rejected.
        using var badIp = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/wol",
            new { name = "External", mac = "AA:BB:CC:DD:EE:03", address = "93.184.216.34" });
        Assert.Equal(HttpStatusCode.BadRequest, badIp.StatusCode);

        // Wake the agentless device and check GET /api/wol reflects wokeUtc.
        using var wakeDevice = await admin.SendJsonAsync(HttpMethod.Post, $"/api/admin/wol/{deviceId}/wake", null);
        Assert.Equal(HttpStatusCode.NoContent, wakeDevice.StatusCode);
        Assert.Equal(2, fakeSender.Sent.Count);
        Assert.Equal(("AA:BB:CC:DD:EE:02", "192.168.1.255", 9), fakeSender.Sent[1]);

        using var listDoc = JsonDocument.Parse(await admin.GetStringAsync("/api/wol"));
        var listed = Assert.Single(listDoc.RootElement.EnumerateArray());
        Assert.Equal(deviceId, listed.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.String, listed.GetProperty("wokeUtc").ValueKind);

        // Remove the agentless device.
        using var removeDevice = await admin.SendJsonAsync(HttpMethod.Delete, $"/api/admin/wol/{deviceId}", null);
        Assert.Equal(HttpStatusCode.NoContent, removeDevice.StatusCode);
        using var emptyDoc = JsonDocument.Parse(await admin.GetStringAsync("/api/wol"));
        Assert.Empty(emptyDoc.RootElement.EnumerateArray());
    }
}
