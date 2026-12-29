using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

public sealed class SchemaFourTests
{
    private static MetricSample Version4() => TestData.Sample(schemaVersion: 4) with
    {
        System = new SystemFacts("3.1.0", ["192.168.1.20"], DateTimeOffset.Parse("2026-12-18T00:00:00Z"),
            new BatteryMetrics(80, true, true, 90))
    };

    [Fact]
    public async Task SystemFactsRoundTrip()
    {
        var sample = await MetricJson.ReadIngestAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(TestData.Json(Version4()))), CancellationToken.None);
        Assert.Equal("3.1.0", sample!.System!.AgentVersion);
        Assert.Equal(80, sample.System.Battery!.Percent);
        Assert.Null(MetricValidation.Validate(sample));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task OlderSchemasRejectSystemFacts(int version)
    {
        var sample = Version4() with { SchemaVersion = version };
        Assert.NotNull(MetricValidation.Validate(sample));
        await Assert.ThrowsAsync<JsonException>(async () => await MetricJson.ReadIngestAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(TestData.Json(sample))), CancellationToken.None));
    }

    [Fact]
    public void DriveDetailsNeedSchemaFourAndStayInBounds()
    {
        var drive = new PhysicalDiskMetrics("0", "Test SSD", "SSD", "Healthy", 40, 2, 100, 0, 0, 500, "NVMe", "FW1.2", 321);
        var sample = Version4() with { PhysicalDisks = [drive] };
        Assert.Null(MetricValidation.Validate(sample));
        Assert.NotNull(MetricValidation.Validate(sample with { SchemaVersion = 3 }));
        Assert.NotNull(MetricValidation.Validate(sample with { PhysicalDisks = [drive with { StartStopCycles = -1 }] }));
        Assert.NotNull(MetricValidation.Validate(sample with { PhysicalDisks = [drive with { Interface = new string('x', 40) }] }));
    }

    [Fact]
    public void BadSystemFactsAreRejected()
    {
        var valid = Version4();
        Assert.NotNull(MetricValidation.Validate(valid with { System = valid.System! with { AgentVersion = "3.1 beta!" } }));
        Assert.NotNull(MetricValidation.Validate(valid with { System = valid.System! with { IpAddresses = ["not an address"] } }));
        Assert.NotNull(MetricValidation.Validate(valid with { System = valid.System! with { Battery = new BatteryMetrics(140, null, null, null) } }));
    }

    [Fact]
    public async Task AMissingSensorIsABadRequest()
    {
        using var factory = new HubFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", HubFactory.ApiKey);
        var json = TestData.Json(Version4()).Replace("\"agentVersion\"", "\"sensors\":[null],\"agentVersion\"");
        using var response = await client.PostAsync("/api/ingest", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task HubReportsVersionsToViewers()
    {
        using var factory = new HubFactory();
        using var client = factory.CookieClient();
        var info = await client.GetFromJsonAsync<JsonElement>("/api/version");
        Assert.False(string.IsNullOrEmpty(info.GetProperty("hubVersion").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/version")).StatusCode);
    }
}
