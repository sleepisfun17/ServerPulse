using System.Globalization;
using System.Management;
using Microsoft.Win32;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>Latest readings of the slower collectors, picked up by the next sample.</summary>
internal sealed class ExtraSnapshots
{
    private GpuMetrics[]? gpus;
    private PhysicalDiskMetrics[]? physicalDisks;
    private MetricDiagnostic[] diagnostics = [];
    private HardwareReading? hardware;

    public (GpuMetrics[]? Gpus, PhysicalDiskMetrics[]? PhysicalDisks) Read(CollectionDiagnostics collector)
    {
        collector.AddRange(Volatile.Read(ref diagnostics));
        return (MergeHardware(Volatile.Read(ref gpus), Volatile.Read(ref hardware)), Volatile.Read(ref physicalDisks));
    }

    public SensorReading[]? Sensors => Volatile.Read(ref hardware) is { Sensors.Length: > 0 } reading ? reading.Sensors : null;

    public void PublishHardware(HardwareReading? value, MetricDiagnostic[] reasons)
    {
        Volatile.Write(ref hardware, value);
        Merge(reasons, "hardware.");
    }

    // Temperature, power, fan and clock come from the hardware library; usage and memory from Windows. Matched by adapter name.
    private static GpuMetrics[]? MergeHardware(GpuMetrics[]? windows, HardwareReading? reading)
    {
        if (windows is null || reading is not { Gpus.Length: > 0 })
            return windows;
        static string Key(string name) => new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return Array.ConvertAll(windows, gpu =>
        {
            var key = Key(gpu.Name);
            var match = reading.Gpus.FirstOrDefault(candidate => Key(candidate.Name) is { Length: > 0 } other && (other == key || other.Contains(key) || key.Contains(other)))
                ?? (windows.Length == 1 && reading.Gpus.Length == 1 ? reading.Gpus[0] : null);
            return match is null ? gpu : gpu with
            {
                TemperatureCelsius = gpu.TemperatureCelsius ?? match.Temperature,
                PowerWatts = gpu.PowerWatts ?? match.PowerWatts,
                FanPercent = gpu.FanPercent ?? match.FanPercent,
                CoreClockMhz = gpu.CoreClockMhz ?? match.CoreClockMhz
            };
        });
    }

    public void PublishGpus(GpuMetrics[]? value, MetricDiagnostic[] reasons)
    {
        Volatile.Write(ref gpus, value);
        Merge(reasons, "gpu.");
    }

    public void PublishPhysicalDisks(PhysicalDiskMetrics[]? value, MetricDiagnostic[] reasons)
    {
        Volatile.Write(ref physicalDisks, value);
        Merge(reasons, "physicalDisk.");
    }

    private void Merge(MetricDiagnostic[] reasons, string prefix)
    {
        lock (this)
        {
            var kept = diagnostics.Where(item => !item.Metric.StartsWith(prefix, StringComparison.Ordinal)).Concat(reasons).ToArray();
            Volatile.Write(ref diagnostics, kept);
        }
    }
}

/// <summary>Graphics adapters of any brand through the Windows GPU performance counters (Windows 10 1709 and later).</summary>
internal static class GpuReader
{
    private const string Scope = @"root\cimv2";

    public static GpuMetrics[]? Read(CollectionDiagnostics diagnostics, DateTimeOffset now)
    {
        var adapters = ReadAdapterNames();
        Dictionary<string, Dictionary<string, double>> engines;
        Dictionary<string, (double Dedicated, double Shared)> memory;
        try
        {
            engines = ReadEngines();
            memory = ReadMemory();
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            diagnostics.Report("gpu.counters", null, DiagnosticReasons.FromException(exception), now);
            return null;
        }

        var ids = adapters.Keys.Concat(engines.Keys).Concat(memory.Keys).Distinct().Where(id => adapters.TryGetValue(id, out var known) ? !known.Name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) : true);
        var result = new List<GpuMetrics>();
        var number = 0;
        var luids = ids.Order(StringComparer.Ordinal).Take(8).ToArray();
        var stable = StableIds(luids, luid => adapters.TryGetValue(luid, out var known) ? known.Hardware : null,
            luid => engines.ContainsKey(luid) || memory.ContainsKey(luid));
        foreach (var luid in luids)
        {
            number++;
            adapters.TryGetValue(luid, out var info);
            engines.TryGetValue(luid, out var types);
            memory.TryGetValue(luid, out var used);
            var engineRows = (types ?? []).OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Take(16)
                .Select(pair => new GpuEngineMetrics(pair.Key, Math.Round(Math.Min(100, pair.Value), 1))).ToArray();
            double? usage = engineRows.Length == 0 ? null : engineRows.Max(engine => engine.UsagePercent);
            result.Add(new GpuMetrics(stable[luid], info.Name ?? $"GPU {number}", usage,
                memory.ContainsKey(luid) ? Gb(used.Dedicated) : null,
                info.DedicatedBytes > 0 ? Gb(info.DedicatedBytes) : null,
                memory.ContainsKey(luid) ? Gb(used.Shared) : null,
                engineRows.Length == 0 ? null : engineRows));
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    private static double Gb(double bytes) => Math.Round(bytes / (1024.0 * 1024 * 1024), 2);

    /// <summary>
    /// Windows gives an adapter a new LUID at every boot, so history and saved choices are keyed by the card's PCI vendor
    /// and device instead. Identical cards are numbered, those with live counters first. An unknown adapter keeps its LUID.
    /// </summary>
    public static Dictionary<string, string> StableIds(IReadOnlyList<string> luids, Func<string, string?> hardware, Func<string, bool> live)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var luid in luids.OrderByDescending(live).ThenBy(value => value, StringComparer.Ordinal))
        {
            if (hardware(luid) is not { } key)
            {
                result[luid] = luid;
                continue;
            }
            var count = seen[key] = seen.GetValueOrDefault(key) + 1;
            result[luid] = count == 1 ? key : string.Create(CultureInfo.InvariantCulture, $"{key}-{count}");
        }
        return result;
    }

    // The DirectX registry keys list every adapter with its LUID, the name, the PCI ids and the dedicated memory size.
    private static Dictionary<string, (string Name, double DedicatedBytes, string? Hardware)> ReadAdapterNames()
    {
        var result = new Dictionary<string, (string, double, string?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\DirectX");
            foreach (var name in root?.GetSubKeyNames() ?? [])
            {
                using var key = root!.OpenSubKey(name);
                if (key?.GetValue("AdapterLuid") is not long luid || key.GetValue("Description") is not string description)
                    continue;
                var memory = key.GetValue("DedicatedVideoMemory") is long bytes ? bytes : 0;
                result[LuidKey((uint)(luid >> 32), (uint)(luid & 0xFFFFFFFF))] = (description.Trim(), memory,
                    key.GetValue("VendorId") is { } vendor && key.GetValue("DeviceId") is { } device
                        ? string.Create(CultureInfo.InvariantCulture, $"pci-{Convert.ToInt64(vendor, CultureInfo.InvariantCulture):x4}-{Convert.ToInt64(device, CultureInfo.InvariantCulture):x4}")
                        : null);
            }
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // Names are optional; counters still produce "GPU n".
        }
        return result;
    }

    public static string LuidKey(uint high, uint low) => string.Create(CultureInfo.InvariantCulture, $"0x{high:X8}_0x{low:X8}");

    private static Dictionary<string, Dictionary<string, double>> ReadEngines()
    {
        var sums = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        using var searcher = new ManagementObjectSearcher(Scope, "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine");
        foreach (ManagementObject row in searcher.Get())
        {
            using (row)
            {
                if (row["Name"] is not string name || ParseLuid(name) is not { } luid || ParseEngineType(name) is not { } type || row["UtilizationPercentage"] is null)
                    continue;
                var value = Convert.ToDouble(row["UtilizationPercentage"], CultureInfo.InvariantCulture);
                if (!sums.TryGetValue(luid, out var types))
                    sums[luid] = types = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                types[type] = types.GetValueOrDefault(type) + value;
            }
        }
        return sums;
    }

    private static Dictionary<string, (double, double)> ReadMemory()
    {
        var result = new Dictionary<string, (double, double)>(StringComparer.OrdinalIgnoreCase);
        using var searcher = new ManagementObjectSearcher(Scope, "SELECT Name, DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory");
        foreach (ManagementObject row in searcher.Get())
        {
            using (row)
            {
                if (row["Name"] is not string name || ParseLuid(name) is not { } luid)
                    continue;
                result[luid] = (Convert.ToDouble(row["DedicatedUsage"] ?? 0UL, CultureInfo.InvariantCulture),
                    Convert.ToDouble(row["SharedUsage"] ?? 0UL, CultureInfo.InvariantCulture));
            }
        }
        return result;
    }

    /// <summary>"pid_4_luid_0x00000000_0x0000A5D4_phys_0_eng_0_engtype_3D" gives "0x00000000_0x0000A5D4".</summary>
    public static string? ParseLuid(string name)
    {
        var start = name.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return null;
        var rest = name[(start + 5)..];
        var end = rest.IndexOf("_phys", StringComparison.OrdinalIgnoreCase);
        return end > 0 ? rest[..end].ToUpperInvariant().Replace("0X", "0x", StringComparison.Ordinal) : null;
    }

    public static string? ParseEngineType(string name)
    {
        var start = name.IndexOf("engtype_", StringComparison.OrdinalIgnoreCase);
        return start < 0 || start + 8 >= name.Length ? null : name[(start + 8)..];
    }
}

/// <summary>Health, temperature, wear and error counts of each physical drive, as the drive reports them to Windows.</summary>
internal static class PhysicalDiskReader
{
    private const string Scope = @"root\Microsoft\Windows\Storage";

    public static PhysicalDiskMetrics[]? Read(CollectionDiagnostics diagnostics, DateTimeOffset now)
    {
        var result = new List<PhysicalDiskMetrics>();
        try
        {
            var scope = new ManagementScope(Scope);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT * FROM MSFT_PhysicalDisk"));
            foreach (ManagementObject disk in searcher.Get())
            {
                using (disk)
                {
                    var id = Convert.ToString(disk["DeviceId"], CultureInfo.InvariantCulture) ?? "";
                    var counters = ReadCounters(scope, disk, id, diagnostics, now);
                    var mediaType = disk["MediaType"] is ushort media ? media switch { 3 => "HDD", 4 => "SSD", 5 => "SCM", _ => null } : null;
                    var busType = disk["BusType"] is ushort bus ? BusName(bus) : null;
                    // An NVMe drive behind a RAID driver does not call itself NVMe; a drive that is not one simply gives no answer.
                    var nvme = busType == "NVMe" || mediaType == "SSD" ? NvmeHealth.Read(id) : null;
                    result.Add(new PhysicalDiskMetrics(
                        id.Length == 0 ? $"disk{result.Count}" : id,
                        (disk["FriendlyName"] as string)?.Trim() is { Length: > 0 } friendly ? friendly : $"Disk {id}",
                        mediaType,
                        disk["HealthStatus"] is ushort health ? health switch { 0 => "Healthy", 1 => "Warning", 2 => "Unhealthy", _ => null } : null,
                        counters.Temperature ?? nvme?.TemperatureCelsius, nvme?.WearPercent ?? counters.Wear, nvme?.PowerOnHours ?? counters.Hours, counters.ReadErrors, counters.WriteErrors,
                        disk["Size"] is ulong size ? Math.Round(size / (1024.0 * 1024 * 1024), 1) : null,
                        busType,
                        (disk["FirmwareVersion"] as string)?.Trim() is { Length: > 0 and <= 32 } firmware ? firmware : null,
                        counters.StartStopCycles));
                }
                if (result.Count >= 64)
                    break;
            }
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            diagnostics.Report("physicalDisk.inventory", null, DiagnosticReasons.FromException(exception), now);
            return null;
        }
        return result.Count == 0 ? null : result.ToArray();
    }

    private static string? BusName(ushort bus) => bus switch
    {
        17 => "NVMe", 11 => "SATA", 3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 9 => "iSCSI", 1 => "SCSI", _ => null
    };

    private static (double? Temperature, double? Wear, long? Hours, long? ReadErrors, long? WriteErrors, long? StartStopCycles) ReadCounters(
        ManagementScope scope, ManagementObject disk, string id, CollectionDiagnostics diagnostics, DateTimeOffset now)
    {
        var found = false;
        try
        {
            using var related = new ManagementObjectSearcher(scope, new RelatedObjectQuery(disk.Path.Path, "MSFT_StorageReliabilityCounter"));
            foreach (ManagementObject counter in related.Get())
            {
                using (counter)
                {
                    found = true;
                    return (Positive(counter["Temperature"], 255), Positive(counter["Wear"], 100), Whole(counter["PowerOnHours"]),
                        Whole(counter["ReadErrorsTotal"]), Whole(counter["WriteErrorsTotal"]), Whole(counter["StartStopCycleCount"]));
                }
            }
        }
        catch (Exception exception) when (exception is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            diagnostics.Report("physicalDisk.reliability", id, DiagnosticReasons.FromException(exception), now);
            return default;
        }
        if (!found)
        {
            // Windows hides temperature and wear from callers that are not administrators.
            var elevated = OperatingSystem.IsWindows() && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            diagnostics.Report("physicalDisk.reliability", id, elevated ? DiagnosticReasons.ProviderMissing : DiagnosticReasons.AccessDenied, now);
        }
        return default;
    }

    // Many drives leave a counter at 0 when they do not report it; 0 degrees or a missing value both mean unknown.
    private static double? Positive(object? value, double max) =>
        value is null ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture) is > 0 and var number && number <= max ? number : null;

    private static long? Whole(object? value) =>
        value is null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture) is >= 0 and var number ? number : null;
}

/// <summary>CPU and GPU sensors through LibreHardwareMonitor. Off with Agent:EnableHardwareSensors=false.</summary>
internal sealed class HardwareWorker(AgentSettings settings, ExtraSnapshots extras, ILogger<HardwareWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var monitor = new HardwareMonitor();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(settings.SampleIntervalSeconds, 5)));
        bool? hadCpu = null;
        do
        {
            var diagnostics = new CollectionDiagnostics();
            var reading = monitor.Read(diagnostics, DateTimeOffset.UtcNow);
            extras.PublishHardware(reading, diagnostics.ToArray());
            var haveCpu = reading.Sensors.Length > 0;
            if (haveCpu != hadCpu)
            {
                if (haveCpu) Logger.LogInformation("CPU temperature readings available.");
                else Logger.LogWarning("No CPU temperature readings ({Reason}). They need the PawnIO driver and an administrator or LocalSystem Agent.", diagnostics.ToArray().FirstOrDefault()?.Reason ?? "no sensor");
                hadCpu = haveCpu;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class GpuWorker(AgentSettings settings, ExtraSnapshots extras, ILogger<GpuWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.SampleIntervalSeconds));
        bool? lastAvailable = null;
        do
        {
            var diagnostics = new CollectionDiagnostics();
            var gpus = GpuReader.Read(diagnostics, DateTimeOffset.UtcNow);
            extras.PublishGpus(gpus, diagnostics.ToArray());
            var available = gpus is not null;
            if (available != lastAvailable)
            {
                if (available) Logger.LogInformation("GPU readings available for {Count} adapter(s).", gpus!.Length);
                else Logger.LogWarning("No GPU readings available ({Reason}).", diagnostics.ToArray().FirstOrDefault()?.Reason ?? "no adapter reported usage");
                lastAvailable = available;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class PhysicalDiskWorker(ExtraSnapshots extras, ILogger<PhysicalDiskWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        // Drive health changes slowly and the query is heavy: every five minutes is plenty.
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            var diagnostics = new CollectionDiagnostics();
            var disks = PhysicalDiskReader.Read(diagnostics, DateTimeOffset.UtcNow);
            extras.PublishPhysicalDisks(disks, diagnostics.ToArray());
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal static class Probe
{
    public static int Run()
    {
        var diagnostics = new CollectionDiagnostics();
        var now = DateTimeOffset.UtcNow;
        Console.WriteLine($"Computer: {Environment.MachineName} (full name {ComputerIdentity.FullName() ?? "same"})");
        var facts = SystemInformation.Read();
        Console.WriteLine($"Agent {facts.AgentVersion}, addresses {(facts.IpAddresses is null ? "none" : string.Join(", ", facts.IpAddresses))}, booted {facts.BootTimeUtc:u}");
        Console.WriteLine(facts.Battery is { } battery
            ? $"Battery: {battery.Percent}% {(battery.Charging == true ? "charging" : battery.OnAcPower == true ? "on AC" : "on battery")}, {battery.MinutesRemaining?.ToString() ?? "unknown"} min left"
            : "Battery: none");
        using (var meter = new EnergyMeter())
        {
            meter.ReadWatts();
            Thread.Sleep(2000);
            Console.WriteLine(meter.ReadWatts() is { } watts ? $"CPU power: {watts} W" : "CPU power: none (Windows has no energy meter for this processor)");
        }
        using (var monitor = new HardwareMonitor())
        {
            monitor.Read(diagnostics, now);   // the first pass only warms the library up
            Thread.Sleep(1500);
            var reading = monitor.Read(diagnostics, now);
            Console.WriteLine(reading.Sensors.Length == 0 ? $"CPU temperature: none ({(HardwareMonitor.IsElevated() ? "PawnIO driver missing or not supported" : "run elevated")})" : "CPU temperature:");
            foreach (var sensor in reading.Sensors)
                Console.WriteLine($"  {sensor.Name}: {sensor.Celsius} C");
            foreach (var card in reading.Gpus)
                Console.WriteLine($"GPU sensors: {card.Name} temp {card.Temperature} C, power {card.PowerWatts} W, fan {card.FanPercent}%, clock {card.CoreClockMhz} MHz");
        }
        var gpus = GpuReader.Read(diagnostics, now);
        Console.WriteLine(gpus is null ? "GPU: none reported" : "GPU:");
        foreach (var gpu in gpus ?? [])
        {
            Console.WriteLine($"  {gpu.Name} [{gpu.Id}] usage {gpu.UsagePercent}% memory {gpu.MemoryUsedGb}/{gpu.MemoryTotalGb} GB shared {gpu.SharedMemoryUsedGb} GB");
            foreach (var engine in gpu.Engines ?? [])
                Console.WriteLine($"    engine {engine.Type}: {engine.UsagePercent}%");
        }
        var disks = PhysicalDiskReader.Read(diagnostics, now);
        Console.WriteLine(disks is null ? "Physical disks: none reported" : "Physical disks:");
        foreach (var disk in disks ?? [])
        {
            Console.WriteLine($"  {disk.Name} ({disk.MediaType ?? "?"}, {disk.SizeGb} GB) {disk.Interface ?? "?"} fw {disk.Firmware ?? "?"} health {disk.Health ?? "?"} cycles {disk.StartStopCycles} temp {disk.TemperatureCelsius} C wear {disk.WearPercent}% hours {disk.PowerOnHours} read errors {disk.ReadErrors} write errors {disk.WriteErrors}");
        }
        foreach (var item in diagnostics.ToArray())
            Console.WriteLine($"  note: {item.Metric} {item.Subject} {item.Reason}");
        return 0;
    }
}
