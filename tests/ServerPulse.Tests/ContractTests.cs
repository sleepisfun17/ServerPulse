using System.Text;
using System.Text.Json;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

public class ContractTests
{
    private static async Task<MetricSample?> ReadAsync(string json)
    {
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return await MetricJson.ReadIngestAsync(body, CancellationToken.None);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SupportedVersionsRoundTrip(int version)
    {
        var sample = await ReadAsync(TestData.Json(TestData.Sample(schemaVersion: version)));

        Assert.NotNull(sample);
        Assert.Null(MetricValidation.Validate(sample));
    }

    [Theory]
    [InlineData("\"thermal\":null")]
    [InlineData("\"diagnostics\":[]")]
    public async Task VersionOneRejectsVersionTwoProperties(string property)
    {
        var json = TestData.Json(TestData.Sample(schemaVersion: 1));
        json = $"{json[..^1]},{property}}}";

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(json));
    }

    [Fact]
    public async Task VersionOneRejectsVmIdentity()
    {
        var sample = TestData.Sample(schemaVersion: 1) with
        {
            HyperV = new HyperVMetrics(TestData.Start, "ok", [new VmMetrics("vm", "Running", 1, 1, "id-1")])
        };

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(TestData.Json(sample)));
        Assert.NotNull(MetricValidation.Validate(sample));
        Assert.Null(MetricValidation.Validate(sample with { SchemaVersion = 2 }));
    }

    [Fact]
    public void ValidatorRejectsDiagnosticsOnVersionOne()
    {
        var sample = TestData.Sample(schemaVersion: 1) with { Diagnostics = [] };

        Assert.NotNull(MetricValidation.Validate(sample));
    }

    [Fact]
    public async Task UnknownMembersAreRejected()
    {
        var json = TestData.Json(TestData.Sample());

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync($"{json[..^1]},\"extra\":1}}"));
    }

    [Fact]
    public async Task DuplicatePropertiesAreRejected()
    {
        var json = TestData.Json(TestData.Sample());

        await Assert.ThrowsAnyAsync<JsonException>(() => ReadAsync($"{json[..^1]},\"hostname\":\"OTHER\"}}"));
    }

    [Theory]
    [InlineData("2026-01-15T10:00:00+00:00")]
    [InlineData("2026-01-15T11:00:00+01:00")]
    [InlineData("2026-01-15T10:00:00")]
    public async Task TimestampsMustEndInZ(string timestamp)
    {
        var json = TestData.Json(TestData.Sample());
        var changed = json.Replace("\"2026-01-15T10:00:00Z\"", $"\"{timestamp}\"").Replace("\\u002B", "+");
        Assert.NotEqual(json, changed);

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(changed));
    }

    [Fact]
    public void ValidatorRejectsBadValues()
    {
        var valid = TestData.Sample();

        Assert.NotNull(MetricValidation.Validate(valid with { SchemaVersion = 4 }));
        Assert.NotNull(MetricValidation.Validate(valid with { Hostname = " " }));
        Assert.NotNull(MetricValidation.Validate(TestData.Sample(cpu: 101)));
        Assert.NotNull(MetricValidation.Validate(TestData.Sample(disks: [TestData.Disk("C:", 1), TestData.Disk("c:", 2)])));
        Assert.NotNull(MetricValidation.Validate(
            TestData.Sample(services: [new("svc", "Running"), new("SVC", "Stopped")])));
        Assert.NotNull(MetricValidation.Validate(TestData.Sample(services: [new("svc", "Broken")])));
    }
}
