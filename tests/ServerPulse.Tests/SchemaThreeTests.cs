using System.Net.Http.Json;
using System.Text.Json;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

public sealed class SchemaThreeTests
{
    private static GpuMetrics Gpu(string id = "0x00000000_0x00011FFA") =>
        new(id, "Test GPU", 12.5, 2, 8, 0.5, [new GpuEngineMetrics("3D", 12.5)]);

    private static PhysicalDiskMetrics Disk(string id = "0") =>
        new(id, "Test SSD", "SSD", "Healthy", 41, 3, 1200, 0, 0, 953.9);

    private static MetricSample Version3() => TestData.Sample() with
    {
        SchemaVersion = 3,
        Gpus = [Gpu()],
        PhysicalDisks = [Disk()],
        Extras = new SystemExtras(12, 1, "Test CPU")
    };

    [Fact]
    public void VersionThreeFieldsAreAcceptedAndRoundTrip()
    {
        var sample = Version3();
        Assert.Null(MetricValidation.Validate(sample));
        var read = JsonSerializer.Deserialize(TestData.Json(sample), MetricJsonContext.Default.MetricSample)!;
        Assert.Equal("Test GPU", read.Gpus![0].Name);
        Assert.Equal(41, read.PhysicalDisks![0].TemperatureCelsius);
        Assert.Equal("Test CPU", read.Extras!.CpuModel);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OlderSchemasCannotCarryVersionThreeFields(int version)
    {
        var sample = Version3() with { SchemaVersion = version };
        Assert.NotNull(MetricValidation.Validate(sample));
        await Assert.ThrowsAsync<JsonException>(async () =>
            await MetricJson.ReadIngestAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(TestData.Json(sample))), CancellationToken.None));
    }

    [Fact]
    public void BadGpuAndDiskValuesAreRejected()
    {
        Assert.NotNull(MetricValidation.Validate(Version3() with { Gpus = [Gpu() with { UsagePercent = 150 }] }));
        Assert.NotNull(MetricValidation.Validate(Version3() with { Gpus = [Gpu(), Gpu()] }));
        Assert.NotNull(MetricValidation.Validate(Version3() with { Gpus = Enumerable.Range(0, 9).Select(i => Gpu($"g{i}")).ToArray() }));
        Assert.NotNull(MetricValidation.Validate(Version3() with { PhysicalDisks = [Disk() with { TemperatureCelsius = 900 }] }));
        Assert.NotNull(MetricValidation.Validate(Version3() with { PhysicalDisks = [Disk(), Disk()] }));
        Assert.NotNull(MetricValidation.Validate(Version3() with { Extras = new SystemExtras(120, null, null) }));
    }

    [Fact]
    public async Task HubKeepsGpuHistoryAndSendsGpusInSamples()
    {
        using var factory = new HubFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent(TestData.Json(Version3()), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Api-Key", HubFactory.ApiKey);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, (await client.SendAsync(request)).StatusCode);
        var nodes = await client.GetFromJsonAsync<JsonElement>("/api/nodes");
        var node = nodes.EnumerateArray().Single(entry => entry.GetProperty("hostname").GetString() == "NODE-A");
        Assert.Equal("Test GPU", node.GetProperty("latest").GetProperty("gpus")[0].GetProperty("name").GetString());
    }
}