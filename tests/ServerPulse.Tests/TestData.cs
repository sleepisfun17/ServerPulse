using System.Text.Json;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset Start = new(2026, 1, 15, 10, 0, 0, TimeSpan.Zero);

    public static MetricSample Sample(
        string hostname = "NODE-A",
        double? cpu = 10,
        double? memory = 20,
        DiskMetrics[]? disks = null,
        ServiceMetrics[]? services = null,
        DateTimeOffset? sampledAt = null,
        int schemaVersion = 2) =>
        new(schemaVersion, hostname, "General", sampledAt ?? Start, "Windows", 100,
            new CpuMetrics(cpu, 4), new MemoryMetrics(4, 12, 16, memory),
            disks, null, services ?? [], null, null, null);

    public static DiskMetrics Disk(string drive, double usedPercent) =>
        new(drive, 50, 50, 100, usedPercent, 0, 0);

    public static string Json(MetricSample sample) =>
        JsonSerializer.Serialize(sample, MetricJsonContext.Default.MetricSample);
}
