using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerPulse.Contracts;

public sealed record MetricSample(
    int SchemaVersion,
    string Hostname,
    string NodeRole,
    DateTimeOffset SampledAtUtc,
    string OsVersion,
    long UptimeSeconds,
    CpuMetrics Cpu,
    MemoryMetrics Memory,
    DiskMetrics[]? Disks,
    NetworkMetrics[]? Network,
    ServiceMetrics[] Services,
    HyperVMetrics? HyperV,
    SqlMetrics? Sql,
    FileServerMetrics? FileServer,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ThermalMetrics? Thermal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MetricDiagnostic[]? Diagnostics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FullName = null);

public sealed record CpuMetrics(double? UsagePercent, int? LogicalCoreCount);

public sealed record MemoryMetrics(double? UsedGb, double? AvailableGb, double? TotalGb, double? UsedPercent);

public sealed record DiskMetrics(
    string Drive,
    double? UsedGb,
    double? FreeGb,
    double? TotalGb,
    double? UsedPercent,
    double? ReadMbPerSecond,
    double? WriteMbPerSecond);

public sealed record NetworkMetrics(string Id, string Name, double? UploadMbPerSecond, double? DownloadMbPerSecond);

public sealed record ServiceMetrics(string Name, string? Status);

public sealed record HyperVMetrics(DateTimeOffset? SampledAtUtc, string Status, VmMetrics[]? Vms);

public sealed record VmMetrics(
    string Name,
    string State,
    double? AssignedRamGb,
    double? CpuPercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VmId = null);

public sealed record SqlMetrics(
    DateTimeOffset? SampledAtUtc,
    string Status,
    string InstanceName,
    long? UserConnections,
    long? TotalServerMemoryKb,
    double? BufferCacheHitRatioPercent);

public sealed record FileServerMetrics(DateTimeOffset? SampledAtUtc, string Status, long? SmbSessions);

public sealed record ThermalMetrics(DateTimeOffset? SampledAtUtc, string Status, ThermalZoneMetrics[]? Zones);

public sealed record ThermalZoneMetrics(
    string Name,
    double? TemperatureCelsius,
    double? PassiveLimitPercent,
    string? ThrottleReason);

public sealed record MetricDiagnostic(string Metric, string? Subject, string Reason, DateTimeOffset ObservedAtUtc);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    Converters = [typeof(UtcDateTimeOffsetConverter)])]
[JsonSerializable(typeof(MetricSample))]
public sealed partial class MetricJsonContext : JsonSerializerContext;

public static class MetricJson
{
    public static async ValueTask<MetricSample?> ReadIngestAsync(Stream body, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(body,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        var root = document.RootElement;
        var sample = root.Deserialize(MetricJsonContext.Default.MetricSample);
        if (sample is { SchemaVersion: 1 } && HasVersionTwoProperties(root))
            throw new JsonException("Thermal, diagnostics, VM identity and full computer name require schemaVersion 2.");

        return sample;
    }

    private static bool HasVersionTwoProperties(JsonElement root)
    {
        if (root.TryGetProperty("thermal", out _) || root.TryGetProperty("diagnostics", out _) || root.TryGetProperty("fullName", out _))
            return true;

        return root.TryGetProperty("hyperV", out var hyperV) && hyperV.ValueKind == JsonValueKind.Object &&
            hyperV.TryGetProperty("vms", out var vms) && vms.ValueKind == JsonValueKind.Array &&
            vms.EnumerateArray().Any(vm => vm.ValueKind == JsonValueKind.Object && vm.TryGetProperty("vmId", out _));
    }
}

public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var value) &&
            reader.GetString()!.EndsWith('Z'))
        {
            return value;
        }

        throw new JsonException("Expected an ISO 8601 UTC timestamp ending in Z.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime);
}
