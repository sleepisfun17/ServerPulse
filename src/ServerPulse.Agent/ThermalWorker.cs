using System.Runtime.InteropServices;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class ThermalWorker(
    AgentSettings settings,
    RoleSnapshots roles,
    ILogger<ThermalWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var query = new ThermalCounterQuery();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.RoleIntervalSeconds));
        string? lastStatus = null;
        do
        {
            var diagnostics = new CollectionDiagnostics();
            var sample = query.Read(diagnostics);
            var details = diagnostics.ToArray();
            roles.Publish(sample, details);
            if (sample.Status != lastStatus)
            {
                if (sample.Status == "unavailable" || sample.Status == "partial")
                    Logger.LogWarning("Windows thermal-zone readings are {Status} ({Reason}).", sample.Status, details.FirstOrDefault()?.Reason);
                else if (lastStatus is not null)
                    Logger.LogInformation("Windows thermal-zone readings recovered.");
                lastStatus = sample.Status;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class ThermalCounterQuery : IDisposable
{
    private const string CounterPath = @"\Thermal Zone Information(*)\";
    private const int MaxZones = 64;
    private readonly WildcardCounter temperature = new(CounterPath + "Temperature");
    private readonly WildcardCounter passiveLimit = new(CounterPath + "% Passive Limit");
    private readonly WildcardCounter throttleReason = new(CounterPath + "Throttle Reasons");
    private SafePdhQueryHandle? query;

    public ThermalMetrics Read(CollectionDiagnostics diagnostics)
    {
        if (query is null)
        {
            var openStatus = PdhNative.OpenQuery(null, 0, out var handle);
            if (openStatus != 0 || handle.IsInvalid)
            {
                handle.Dispose();
                return Unavailable(diagnostics, DateTimeOffset.UtcNow, DiagnosticReasons.FromPdh(openStatus));
            }

            query = handle;
        }

        // Attempt each binding so counters missing on a specific machine stay independent.
        var temperatureBound = temperature.TryBind(query);
        var passiveLimitBound = passiveLimit.TryBind(query);
        var throttleReasonBound = throttleReason.TryBind(query);
        if (temperatureBound || passiveLimitBound || throttleReasonBound)
        {
            var status = PdhNative.CollectQueryData(query);
            if (status != 0)
            {
                if (status == PdhNative.InvalidHandle)
                    Dispose();
                return Unavailable(diagnostics, DateTimeOffset.UtcNow, DiagnosticReasons.FromPdh(status));
            }
        }

        var temperatures = temperature.Read();
        var limits = passiveLimit.Read();
        var reasons = throttleReason.Read();
        var sampledAt = DateTimeOffset.UtcNow;
        var names = temperatures.Values.Keys.Concat(limits.Values.Keys).Concat(reasons.Values.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(MaxZones);
        var zones = new List<ThermalZoneMetrics>();
        foreach (var name in names)
        {
            var kelvin = ReadValue(temperatures, "thermal.temperatureCelsius", name, 1, 1273, diagnostics, sampledAt);
            var limit = ReadValue(limits, "thermal.passiveLimitPercent", name, 0, 100, diagnostics, sampledAt);
            var reason = ReadValue(reasons, "thermal.throttleReason", name, 0, 2, diagnostics, sampledAt);
            zones.Add(new ThermalZoneMetrics(name, kelvin - 273.15, limit, reason switch
            {
                0 => "none",
                1 => "thermal",
                2 => "electrical",
                _ => null
            }));
        }

        if (zones.Count == 0)
        {
            var failures = new[] { temperatures.Failure, limits.Failure, reasons.Failure };
            var failure = failures.Contains(DiagnosticReasons.AccessDenied) ? DiagnosticReasons.AccessDenied :
                failures.Contains(DiagnosticReasons.ReadFailed) ? DiagnosticReasons.ReadFailed : DiagnosticReasons.ProviderMissing;
            return Unavailable(diagnostics, sampledAt, failure);
        }

        var sampleStatus = zones.All(zone => zone.TemperatureCelsius is null && zone.PassiveLimitPercent is null && zone.ThrottleReason is null)
            ? "unavailable" : zones.Any(zone => zone.TemperatureCelsius is null || zone.PassiveLimitPercent is null || zone.ThrottleReason is null)
                ? "partial" : "ok";
        return new ThermalMetrics(sampledAt, sampleStatus, zones.ToArray());
    }

    public void Dispose()
    {
        query?.Dispose();
        query = null;
        temperature.Clear();
        passiveLimit.Clear();
        throttleReason.Clear();
    }

    private static long? ReadValue(CounterRows readings, string metric, string zone, int min, int max,
        CollectionDiagnostics diagnostics, DateTimeOffset observedAt)
    {
        var reason = readings.Failure ?? DiagnosticReasons.ProviderMissing;
        if (readings.Values.TryGetValue(zone, out var reading))
        {
            if (PdhNative.IsUsable(reading.Status) && reading.FirstValue >= min && reading.FirstValue <= max)
                return reading.FirstValue;
            reason = DiagnosticReasons.FromPdh(reading.Status);
        }

        diagnostics.Report(metric, zone, reason, observedAt);
        return null;
    }

    private static ThermalMetrics Unavailable(CollectionDiagnostics diagnostics, DateTimeOffset observedAt, string reason)
    {
        diagnostics.Report("thermal.zones", null, reason, observedAt);
        return new ThermalMetrics(observedAt, "unavailable", null);
    }
}
