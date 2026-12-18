namespace ServerPulse.Hub;

internal sealed class AlertOptions
{
    public int OfflineAfterSeconds { get; set; } = 15;
    public int StartupGraceSeconds { get; set; } = 60;
    public SustainedAlertOptions Cpu { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public CapacityAlertOptions Drive { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public SustainedAlertOptions Memory { get; set; } = new() { RaisePercent = 90, ClearPercent = 85 };
    public int ServiceStoppedReadings { get; set; } = 2;

    public AlertOptions Clone() => new()
    {
        OfflineAfterSeconds = OfflineAfterSeconds,
        StartupGraceSeconds = StartupGraceSeconds,
        Cpu = new SustainedAlertOptions { RaisePercent = Cpu.RaisePercent, ClearPercent = Cpu.ClearPercent, RaiseAfterSeconds = Cpu.RaiseAfterSeconds, ClearAfterSeconds = Cpu.ClearAfterSeconds },
        Drive = new CapacityAlertOptions { RaisePercent = Drive.RaisePercent, ClearPercent = Drive.ClearPercent },
        Memory = new SustainedAlertOptions { RaisePercent = Memory.RaisePercent, ClearPercent = Memory.ClearPercent, RaiseAfterSeconds = Memory.RaiseAfterSeconds, ClearAfterSeconds = Memory.ClearAfterSeconds },
        ServiceStoppedReadings = ServiceStoppedReadings,
    };

    /// <summary>Applies one machine's own raise levels on top of the Hub defaults. The clear level stays 5 points below.</summary>
    public AlertOptions WithThresholds(AlertThresholds? thresholds)
    {
        var result = Clone();
        if (thresholds is null)
            return result;
        Set(result.Cpu, thresholds.CpuRaisePercent);
        Set(result.Memory, thresholds.MemoryRaisePercent);
        Set(result.Drive, thresholds.DriveRaisePercent);
        return result;

        static void Set(CapacityAlertOptions target, double? raise)
        {
            if (raise is not { } value)
                return;
            target.RaisePercent = value;
            target.ClearPercent = Math.Max(0, value - 5);
        }
    }

    public void Validate()
    {
        if (OfflineAfterSeconds < 2)
            throw new InvalidOperationException("Hub:Alerts:OfflineAfterSeconds must be at least 2.");
        if (StartupGraceSeconds < 0)
            throw new InvalidOperationException("Hub:Alerts:StartupGraceSeconds cannot be negative.");
        ValidateSustained(Cpu, "Cpu");
        ValidatePercents(Drive, "Drive");
        ValidateSustained(Memory, "Memory");
        if (ServiceStoppedReadings < 1)
            throw new InvalidOperationException("Hub:Alerts:ServiceStoppedReadings must be at least 1.");
    }

    private static void ValidateSustained(SustainedAlertOptions options, string name)
    {
        ValidatePercents(options, name);
        if (options.RaiseAfterSeconds < 0 || options.ClearAfterSeconds < 0)
            throw new InvalidOperationException($"Hub:Alerts:{name} durations cannot be negative.");
    }

    private static void ValidatePercents(CapacityAlertOptions options, string name)
    {
        if (!(options.ClearPercent >= 0 && options.ClearPercent < options.RaisePercent && options.RaisePercent < 100))
        {
            throw new InvalidOperationException(
                $"Hub:Alerts:{name} requires 0 <= ClearPercent < RaisePercent < 100.");
        }
    }
}

internal sealed record AlertThresholds(double? CpuRaisePercent, double? MemoryRaisePercent, double? DriveRaisePercent)
{
    public static bool IsValid(AlertThresholds? value) => value is null ||
        new[] { value.CpuRaisePercent, value.MemoryRaisePercent, value.DriveRaisePercent }
            .All(percent => percent is null || percent is >= 10 and <= 99);
}

internal class CapacityAlertOptions
{
    public double RaisePercent { get; set; }
    public double ClearPercent { get; set; }
}

internal sealed class SustainedAlertOptions : CapacityAlertOptions
{
    public int RaiseAfterSeconds { get; set; } = 60;
    public int ClearAfterSeconds { get; set; } = 30;
}
