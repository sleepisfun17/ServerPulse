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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FullName = null,
    // Schema version 3.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GpuMetrics[]? Gpus = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PhysicalDiskMetrics[]? PhysicalDisks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SystemExtras? Extras = null,
    // Schema version 4.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SystemFacts? System = null);

/// <summary>One graphics adapter. Usage is the busiest engine; memory comes from the Windows GPU counters.</summary>
public sealed record GpuMetrics(
    string Id,
    string Name,
    double? UsagePercent,
    double? MemoryUsedGb,
    double? MemoryTotalGb,
    double? SharedMemoryUsedGb,
    GpuEngineMetrics[]? Engines,
    double? TemperatureCelsius = null,
    double? PowerWatts = null,
    double? FanPercent = null,
    double? CoreClockMhz = null);

public sealed record GpuEngineMetrics(string Type, double? UsagePercent);

/// <summary>One physical drive as Windows reports it (health, temperature and wear come from the drive itself).</summary>
public sealed record PhysicalDiskMetrics(
    string Id,
    string Name,
    string? MediaType,
    string? Health,
    double? TemperatureCelsius,
    double? WearPercent,
    long? PowerOnHours,
    long? ReadErrors,
    long? WriteErrors,
    double? SizeGb,
    // Schema version 4.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Interface = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Firmware = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? StartStopCycles = null);

/// <summary>Small extras: page file use, processor queue length (the Windows stand-in for load average) and the CPU model.</summary>
/// <summary>What the Agent knows about its computer that does not change from second to second.</summary>
public sealed record SystemFacts(
    string? AgentVersion,
    string[]? IpAddresses,
    DateTimeOffset? BootTimeUtc,
    BatteryMetrics? Battery,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SensorReading[]? Sensors = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? MacAddresses = null);

/// <summary>A temperature from a hardware sensor library (CPU package, hottest core). Kind is CPU, Board or Other.</summary>
public sealed record SensorReading(string Id, string Name, string Kind, double Celsius);

/// <summary>Present only on computers with a battery.</summary>
public sealed record BatteryMetrics(double? Percent, bool? Charging, bool? OnAcPower, int? MinutesRemaining);

public sealed record SystemExtras(double? PageFileUsedPercent, int? ProcessorQueueLength, string? CpuModel);

/// <param name="PowerWatts">Schema version 5. Average power of all processor packages since the sample before, from the energy meter in Windows.</param>
public sealed record CpuMetrics(double? UsagePercent, int? LogicalCoreCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PowerWatts = null);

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
    /// <summary>The newest version, which Agents send first.</summary>
    public const int SchemaVersion = 6;

    /// <summary>The same sample for a Hub from before version 6, which refuses fields it does not know.</summary>
    public static MetricSample ToVersionFive(MetricSample sample) =>
        sample with { SchemaVersion = 5, System = sample.System is null ? null : sample.System with { MacAddresses = null } };

    /// <summary>The same sample for a Hub from before version 5, which refuses fields it does not know.</summary>
    public static MetricSample ToVersionFour(MetricSample sample) =>
        sample with
        {
            SchemaVersion = 4,
            Cpu = sample.Cpu with { PowerWatts = null },
            System = sample.System is null ? null : sample.System with { MacAddresses = null }
        };

    public static async ValueTask<MetricSample?> ReadIngestAsync(Stream body, CancellationToken cancellationToken)
    {
        using var document = await JsonDocument.ParseAsync(body,
            new JsonDocumentOptions { AllowDuplicateProperties = false }, cancellationToken);
        var root = document.RootElement;
        var sample = root.Deserialize(MetricJsonContext.Default.MetricSample);
        if (sample is { SchemaVersion: 1 } && HasVersionTwoProperties(root))
            throw new JsonException("Thermal, diagnostics, VM identity and full computer name require schemaVersion 2.");
        if (sample is { SchemaVersion: < 3 } && (root.TryGetProperty("gpus", out _) || root.TryGetProperty("physicalDisks", out _) || root.TryGetProperty("extras", out _)))
            throw new JsonException("GPU, physical disk and extra metrics require schemaVersion 3.");
        if (sample is { SchemaVersion: < 4 } && root.TryGetProperty("system", out _))
            throw new JsonException("System facts require schemaVersion 4.");
        if (sample is { SchemaVersion: < 5 } && root.TryGetProperty("cpu", out var cpu) && cpu.ValueKind == JsonValueKind.Object && cpu.TryGetProperty("powerWatts", out _))
            throw new JsonException("Processor power requires schemaVersion 5.");
        if (sample is { SchemaVersion: < 6 } && root.TryGetProperty("system", out var system) && system.ValueKind == JsonValueKind.Object && system.TryGetProperty("macAddresses", out _))
            throw new JsonException("Network adapter MAC addresses require schemaVersion 6.");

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
