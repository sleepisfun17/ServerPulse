using LibreHardwareMonitor.Hardware;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>What LibreHardwareMonitor reads: CPU temperatures (needs the PawnIO driver) and, for graphics cards, temperature, power, fan and clock.</summary>
internal sealed record HardwareReading(SensorReading[] Sensors, HardwareGpu[] Gpus);

internal sealed record HardwareGpu(string Name, double? Temperature, double? PowerWatts, double? FanPercent, double? CoreClockMhz);

internal sealed class HardwareMonitor : IDisposable
{
    private Computer? _computer;
    private readonly HashSet<IHardware> _unsafe = [], _answered = [];

    public static bool IsElevated() =>
        OperatingSystem.IsWindows() && new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
            .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

    public HardwareReading Read(CollectionDiagnostics diagnostics, DateTimeOffset now)
    {
        List<SensorReading> sensors = [];
        List<HardwareGpu> gpus = [];
        try
        {
            if (_computer is null)
            {
                _computer = new Computer { IsCpuEnabled = true, IsGpuEnabled = true };
                _computer.Open();
                foreach (var hardware in _computer.Hardware)
                    if (!AmdGpuGuard.Apply(hardware)) _unsafe.Add(hardware);
            }

            var lostGpu = false;
            var sawCpu = false;
            foreach (var hardware in _computer.Hardware)
            {
                if (_unsafe.Contains(hardware)) continue;
                Refresh(hardware);
                if (hardware.HardwareType == HardwareType.GpuAmd)
                {
                    if (AmdGpuGuard.HasAnswer(hardware)) _answered.Add(hardware);
                    else if (_answered.Contains(hardware)) { lostGpu = true; continue; } // the library would repeat its last numbers
                }
                switch (hardware.HardwareType)
                {
                    case HardwareType.Cpu:
                        sawCpu = true;
                        sensors.AddRange(CpuSensors(hardware));
                        break;
                    case HardwareType.GpuAmd or HardwareType.GpuNvidia or HardwareType.GpuIntel:
                        gpus.Add(Gpu(hardware));
                        break;
                }
            }

            if (sawCpu && sensors.Count == 0)
                diagnostics.Report("hardware.cpuTemperature", null, IsElevated() ? DiagnosticReasons.ProviderMissing : DiagnosticReasons.AccessDenied, now);
            // The driver restarted: connect again at the next reading.
            if (lostGpu)
                Dispose();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            diagnostics.Report("hardware.read", null, DiagnosticReasons.ReadFailed, now);
            Dispose();
        }
        return new HardwareReading([.. sensors], [.. gpus]);
    }

    private static void Refresh(IHardware hardware)
    {
        hardware.Update();
        foreach (var sub in hardware.SubHardware)
            Refresh(sub);
    }

    private static IEnumerable<SensorReading> CpuSensors(IHardware cpu)
    {
        var temperatures = cpu.Sensors.Where(sensor => sensor.SensorType == SensorType.Temperature && sensor.Value is > 0 and < 150).ToArray();
        // One whole-CPU number plus the hottest core; the per-core values would be 24 near-identical lines.
        var package = temperatures.FirstOrDefault(sensor => sensor.Name is "CPU Package" or "Core (Tctl/Tdie)" or "CPU (Tctl/Tdie)" or "Core (Tdie)" or "Tctl/Tdie")
            ?? temperatures.FirstOrDefault(sensor => sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
        if (package?.Value is { } packageValue)
            yield return new SensorReading("cpu:package", "CPU package", "CPU", Math.Round(packageValue, 1));
        var cores = temperatures.Where(sensor => sensor.Name.StartsWith("CPU Core #", StringComparison.OrdinalIgnoreCase) || sensor.Name.StartsWith("Core #", StringComparison.OrdinalIgnoreCase)).ToArray();
        var max = temperatures.FirstOrDefault(sensor => sensor.Name == "Core Max")?.Value ?? (cores.Length > 0 ? cores.Max(sensor => sensor.Value) : null);
        if (max is { } maxValue && (package?.Value is not { } p || Math.Abs(maxValue - p) >= 0.05))
            yield return new SensorReading("cpu:max", "CPU hottest core", "CPU", Math.Round(maxValue, 1));
        if (package is null && max is null && temperatures.Length > 0 && temperatures[0].Value is { } first)
            yield return new SensorReading("cpu:main", temperatures[0].Name, "CPU", Math.Round(first, 1));
    }

    private static HardwareGpu Gpu(IHardware gpu)
    {
        double? Value(SensorType type, params string[] names) => gpu.Sensors
            .Where(sensor => sensor.SensorType == type && sensor.Value is { } value && double.IsFinite(value))
            .OrderBy(sensor => Array.IndexOf(names, sensor.Name) is var index && index < 0 ? int.MaxValue : index)
            .Select(sensor => (double?)sensor.Value).FirstOrDefault();

        var temperature = Value(SensorType.Temperature, "GPU Core", "GPU Hot Spot", "GPU Temperature");
        var power = Value(SensorType.Power, "GPU Package", "GPU Core", "GPU Power");
        var fan = Value(SensorType.Control, "GPU Fan", "GPU Fan 1");
        var clock = Value(SensorType.Clock, "GPU Core");
        return new HardwareGpu(gpu.Name, temperature is > 0 and < 150 ? Math.Round(temperature.Value, 1) : null,
            power is >= 0 and < 2000 ? Math.Round(power.Value, 1) : null, fan is >= 0 and <= 100 ? Math.Round(fan.Value) : null,
            clock is > 0 and < 10000 ? Math.Round(clock.Value) : null);
    }

    public void Dispose()
    {
        try { _computer?.Close(); } catch (Exception exception) when (exception is not OutOfMemoryException) { }
        _computer = null;
        _unsafe.Clear();
        _answered.Clear();
    }
}
