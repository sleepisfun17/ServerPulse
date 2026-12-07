namespace ServerPulse.Hub;

internal sealed class AlertOptions
{
    public int OfflineAfterSeconds { get; set; } = 15;
    public int StartupGraceSeconds { get; set; } = 60;
    public SustainedAlertOptions Cpu { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public CapacityAlertOptions Drive { get; set; } = new() { RaisePercent = 85, ClearPercent = 80 };
    public SustainedAlertOptions Memory { get; set; } = new() { RaisePercent = 90, ClearPercent = 85 };
    public int ServiceStoppedReadings { get; set; } = 2;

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
