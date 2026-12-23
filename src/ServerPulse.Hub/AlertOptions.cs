namespace ServerPulse.Hub;

internal sealed class AlertOptions
{
    /// <summary>The dashboard shows a computer as offline after this time.</summary>
    public int OfflineAfterSeconds { get; set; } = 15;
    /// <summary>An offline computer raises an alert after this time, long enough for a restart or an Agent update.</summary>
    public int OfflineAlertAfterSeconds { get; set; } = 120;
    /// <summary>Set per computer: false for one that is often switched off.</summary>
    internal bool OfflineAlert { get; set; } = true;
    public int StartupGraceSeconds { get; set; } = 60;
    public SustainedAlertOptions Cpu { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public CapacityAlertOptions Drive { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public SustainedAlertOptions Memory { get; set; } = new() { RaisePercent = 90, ClearPercent = 85 };
    public int ServiceStoppedReadings { get; set; } = 2;
    public TemperatureAlertOptions CpuTemperature { get; set; } = new() { RaiseCelsius = 90, ClearCelsius = 85, RaiseAfterSeconds = 300 };
    public TemperatureAlertOptions GpuTemperature { get; set; } = new() { RaiseCelsius = 90, ClearCelsius = 85, RaiseAfterSeconds = 300 };
    // Drive readings refresh every five minutes, so ten minutes means at least two hot readings.
    public TemperatureAlertOptions HddTemperature { get; set; } = new() { RaiseCelsius = 55, ClearCelsius = 50, RaiseAfterSeconds = 600 };
    public TemperatureAlertOptions SsdTemperature { get; set; } = new() { RaiseCelsius = 70, ClearCelsius = 65, RaiseAfterSeconds = 600 };
    /// <summary>A drive that has used this much of its rated write life raises an alert.</summary>
    public double DriveWearPercent { get; set; } = 90;

    public AlertOptions Clone() => new()
    {
        OfflineAfterSeconds = OfflineAfterSeconds,
        OfflineAlertAfterSeconds = OfflineAlertAfterSeconds,
        OfflineAlert = OfflineAlert,
        StartupGraceSeconds = StartupGraceSeconds,
        Cpu = new SustainedAlertOptions { RaisePercent = Cpu.RaisePercent, ClearPercent = Cpu.ClearPercent, RaiseAfterSeconds = Cpu.RaiseAfterSeconds, ClearAfterSeconds = Cpu.ClearAfterSeconds },
        Drive = new CapacityAlertOptions { RaisePercent = Drive.RaisePercent, ClearPercent = Drive.ClearPercent },
        Memory = new SustainedAlertOptions { RaisePercent = Memory.RaisePercent, ClearPercent = Memory.ClearPercent, RaiseAfterSeconds = Memory.RaiseAfterSeconds, ClearAfterSeconds = Memory.ClearAfterSeconds },
        ServiceStoppedReadings = ServiceStoppedReadings,
        CpuTemperature = CpuTemperature.Clone(),
        GpuTemperature = GpuTemperature.Clone(),
        HddTemperature = HddTemperature.Clone(),
        SsdTemperature = SsdTemperature.Clone(),
        DriveWearPercent = DriveWearPercent,
    };

    /// <summary>Applies one machine's own raise levels on top of the Hub defaults. The clear level stays 5 points below.</summary>
    public AlertOptions WithThresholds(AlertThresholds? thresholds)
    {
        var result = Clone();
        if (thresholds is null)
            return result;
        result.OfflineAlert = thresholds.OfflineAlert ?? true;
        Set(result.Cpu, thresholds.CpuRaisePercent);
        Set(result.Memory, thresholds.MemoryRaisePercent);
        Set(result.Drive, thresholds.DriveRaisePercent);
        SetCelsius(result.CpuTemperature, thresholds.CpuTemperatureCelsius);
        SetCelsius(result.GpuTemperature, thresholds.GpuTemperatureCelsius);
        SetCelsius(result.HddTemperature, thresholds.DriveTemperatureCelsius);
        SetCelsius(result.SsdTemperature, thresholds.DriveTemperatureCelsius);
        return result;

        static void SetCelsius(TemperatureAlertOptions target, double? raise)
        {
            if (raise is not { } value)
                return;
            target.RaiseCelsius = value;
            target.ClearCelsius = value - 5;
        }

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
        if (OfflineAlertAfterSeconds < 0)
            throw new InvalidOperationException("Hub:Alerts:OfflineAlertAfterSeconds cannot be negative.");
        if (StartupGraceSeconds < 0)
            throw new InvalidOperationException("Hub:Alerts:StartupGraceSeconds cannot be negative.");
        ValidateSustained(Cpu, "Cpu");
        ValidatePercents(Drive, "Drive");
        ValidateSustained(Memory, "Memory");
        ValidateTemperature(CpuTemperature, "CpuTemperature");
        ValidateTemperature(GpuTemperature, "GpuTemperature");
        ValidateTemperature(HddTemperature, "HddTemperature");
        ValidateTemperature(SsdTemperature, "SsdTemperature");
        if (DriveWearPercent is not (> 0 and <= 100))
            throw new InvalidOperationException("Hub:Alerts:DriveWearPercent must be above 0 and at most 100.");
        if (ServiceStoppedReadings < 1)
            throw new InvalidOperationException("Hub:Alerts:ServiceStoppedReadings must be at least 1.");
    }

    private static void ValidateTemperature(TemperatureAlertOptions options, string name)
    {
        if (!(options.ClearCelsius >= 0 && options.ClearCelsius < options.RaiseCelsius && options.RaiseCelsius <= 150)
            || options.RaiseAfterSeconds < 0 || options.ClearAfterSeconds < 0)
            throw new InvalidOperationException($"Hub:Alerts:{name} requires 0 <= ClearCelsius < RaiseCelsius <= 150 and non-negative durations.");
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

internal sealed record AlertThresholds(double? CpuRaisePercent, double? MemoryRaisePercent, double? DriveRaisePercent,
    double? CpuTemperatureCelsius = null, double? GpuTemperatureCelsius = null, double? DriveTemperatureCelsius = null,
    bool? OfflineAlert = null)
{
    public static bool IsValid(AlertThresholds? value) => value is null ||
        new[] { value.CpuRaisePercent, value.MemoryRaisePercent, value.DriveRaisePercent }
            .All(percent => percent is null || percent is >= 10 and <= 99) &&
        AreValidTemperatures(value);

    public static bool AreValidTemperatures(AlertThresholds? value) => value is null ||
        new[] { value.CpuTemperatureCelsius, value.GpuTemperatureCelsius, value.DriveTemperatureCelsius }
            .All(celsius => celsius is null || celsius is >= 30 and <= 120);
}

internal class CapacityAlertOptions
{
    public double RaisePercent { get; set; }
    public double ClearPercent { get; set; }
}

internal sealed class TemperatureAlertOptions
{
    public double RaiseCelsius { get; set; }
    public double ClearCelsius { get; set; }
    public int RaiseAfterSeconds { get; set; }
    public int ClearAfterSeconds { get; set; } = 60;

    public TemperatureAlertOptions Clone() => (TemperatureAlertOptions)MemberwiseClone();
}

internal sealed class SustainedAlertOptions : CapacityAlertOptions
{
    public int RaiseAfterSeconds { get; set; } = 60;
    public int ClearAfterSeconds { get; set; } = 30;
}
