using System.Text.Json.Serialization;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class HourlyHistory(double cpuThresholdPercent = HourBucket.DefaultCpuThresholdPercent)
{
    private static readonly TimeSpan UsageGap = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ThermalGap = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(1);

    private readonly SortedDictionary<DateTimeOffset, HourBucket> _hours = [];
    private DateTimeOffset? _newestHour;
    private Observation? _lastUsage;
    private Observation? _lastThermal;
    private DateTimeOffset? _lastThermalSampleUtc;
    private DateTimeOffset? _lastReceiptUtc;
    private long? _lastUptimeSeconds;

    public bool Observe(MetricSample sample, TimeProvider clock, long timestamp, DateTimeOffset receivedAt, bool continuous)
    {
        var changed = Advance(receivedAt);
        if (_lastReceiptUtc is { } previousReceipt && receivedAt < previousReceipt)
        {
            BreakContinuity();
            return changed;
        }

        _lastReceiptUtc = receivedAt;
        var restarted = sample.UptimeSeconds < _lastUptimeSeconds;
        if (!continuous || restarted)
            BreakContinuity();
        if (restarted)
            _lastThermalSampleUtc = null;
        _lastUptimeSeconds = sample.UptimeSeconds;

        var observation = new Observation(receivedAt, timestamp, sample.Cpu.UsagePercent, sample.Memory.UsedPercent);
        if (_lastUsage is { } lastUsage && CanBridge(lastUsage, observation, UsageGap, clock))
        {
            var cpu = observation.Cpu is not null ? lastUsage.Cpu : null;
            var memory = observation.Memory is not null ? lastUsage.Memory : null;
            if (cpu is not null || memory is not null)
            {
                AddInterval(lastUsage.ReceivedAtUtc, receivedAt, cpu, memory, null);
                changed = true;
            }
        }
        _lastUsage = observation;

        if (observation.Cpu is not null || observation.Memory is not null)
        {
            var hour = GetBucket(receivedAt);
            hour.Cpu = hour.Cpu.AddPeak(observation.Cpu, receivedAt);
            hour.Memory = hour.Memory.AddPeak(observation.Memory, receivedAt);
            changed = true;
        }

        return ObserveThermal(sample.Thermal, observation, clock) || changed;
    }

    public bool Advance(DateTimeOffset now)
    {
        var hour = HourStart(now);
        if (_newestHour is { } newestHour && hour <= newestHour)
            return false;

        _newestHour = hour;
        var cutoff = hour.AddDays(-7);
        var removed = false;
        while (_hours.Count != 0 && _hours.First().Key < cutoff)
        {
            _hours.Remove(_hours.First().Key);
            removed = true;
        }
        return removed;
    }

    public HourBucket[] Checkpoint() => _hours.Values.Select(hour => hour with { }).ToArray();

    public void Restore(HourBucket[] hours, DateTimeOffset now)
    {
        var currentHour = HourStart(now);
        var cutoff = currentHour.AddDays(-7);
        foreach (var hour in hours)
        {
            if (hour is not null && hour.HourStartUtc >= cutoff && hour.HourStartUtc <= currentHour && hour.IsValid())
                _hours[hour.HourStartUtc] = hour;
        }
        _newestHour = currentHour;
    }

    public HourlyPeak[] Read(DateTimeOffset now)
    {
        var currentHour = HourStart(now);
        return _hours.Values.Select(hour => hour.ToResponse(hour.HourStartUtc == currentHour)).ToArray();
    }

    public static DateTimeOffset HourStart(DateTimeOffset timestamp) =>
        new(timestamp.UtcTicks - (timestamp.UtcTicks % TimeSpan.TicksPerHour), TimeSpan.Zero);

    private bool ObserveThermal(ThermalMetrics? thermal, Observation observation, TimeProvider clock)
    {
        if (thermal?.SampledAtUtc is not { } sampledAt)
        {
            _lastThermal = null;
            return false;
        }

        var previousSampleUtc = _lastThermalSampleUtc;
        if (sampledAt <= previousSampleUtc)
            return false;
        _lastThermalSampleUtc = sampledAt;

        var zones = thermal.Zones ?? [];
        bool? throttled = zones.Any(zone => zone.ThrottleReason == "thermal") ? true
            : zones.Length != 0 && zones.All(zone => zone.ThrottleReason is "none" or "electrical") ? false
            : null;
        var current = observation with { Throttled = throttled };
        var changed = false;
        if (_lastThermal is { Throttled: { } previousState } previous && throttled is not null &&
            previousSampleUtc is { } previousSample && sampledAt - previousSample <= ThermalGap &&
            CanBridge(previous, current, ThermalGap, clock))
        {
            AddInterval(previous.ReceivedAtUtc, current.ReceivedAtUtc, null, null, previousState);
            changed = true;
        }
        _lastThermal = current;

        var hottest = zones.Where(zone => zone.TemperatureCelsius is not null)
            .OrderByDescending(zone => zone.TemperatureCelsius).FirstOrDefault();
        if (hottest?.TemperatureCelsius is not { } temperature)
            return changed;

        var hour = GetBucket(current.ReceivedAtUtc);
        if (hour.TemperaturePeakCelsius is null || temperature > hour.TemperaturePeakCelsius)
        {
            hour.TemperaturePeakCelsius = temperature;
            hour.TemperaturePeakAtUtc = current.ReceivedAtUtc;
            hour.TemperaturePeakZone = hottest.Name;
            return true;
        }
        return changed;
    }

    private void BreakContinuity()
    {
        _lastUsage = null;
        _lastThermal = null;
    }

    private void AddInterval(DateTimeOffset start, DateTimeOffset end, double? cpu, double? memory, bool? throttled)
    {
        while (start < end)
        {
            var hour = GetBucket(start);
            var nextHour = hour.HourStartUtc.AddHours(1);
            var segmentEnd = end < nextHour ? end : nextHour;
            var seconds = (segmentEnd - start).TotalSeconds;
            if (cpu is { } cpuPercent)
            {
                hour.Cpu = hour.Cpu.AddInterval(cpuPercent, seconds).AddPeak(cpuPercent, start);
                if (cpuPercent > hour.CpuThresholdPercent)
                    hour.CpuAboveThresholdSeconds += seconds;
            }
            if (memory is { } memoryPercent)
                hour.Memory = hour.Memory.AddInterval(memoryPercent, seconds).AddPeak(memoryPercent, start);
            if (throttled is { } isThrottled)
            {
                hour.ThermalObservedSeconds += seconds;
                if (isThrottled)
                    hour.ThermalThrottledSeconds += seconds;
            }
            start = segmentEnd;
        }
    }

    private HourBucket GetBucket(DateTimeOffset timestamp)
    {
        var key = HourStart(timestamp);
        if (!_hours.TryGetValue(key, out var bucket))
        {
            bucket = new HourBucket(key) { CpuThresholdPercent = cpuThresholdPercent };
            _hours.Add(key, bucket);
        }
        return bucket;
    }

    private static bool CanBridge(Observation previous, Observation current, TimeSpan maxGap, TimeProvider clock)
    {
        var wall = current.ReceivedAtUtc - previous.ReceivedAtUtc;
        var elapsed = clock.GetElapsedTime(previous.Timestamp, current.Timestamp);
        return wall > TimeSpan.Zero && wall <= maxGap && elapsed > TimeSpan.Zero && elapsed <= maxGap &&
            (wall - elapsed).Duration() <= ClockTolerance;
    }

    private sealed record Observation(DateTimeOffset ReceivedAtUtc, long Timestamp, double? Cpu, double? Memory,
        bool? Throttled = null);
}

internal sealed record HourBucket(DateTimeOffset HourStartUtc)
{
    public UsageTotals Cpu { get; set; }
    public UsageTotals Memory { get; set; }
    public const double DefaultCpuThresholdPercent = 85;

    // Each hour keeps the threshold it was measured against, so changing Hub:Alerts never rewrites saved hours.
    // Files written before the threshold became configurable have neither property and mean 85%.
    public double CpuThresholdPercent { get; set; } = DefaultCpuThresholdPercent;
    public double CpuAboveThresholdSeconds { get; set; }

    // Reads the pre-configurable property name from older history files; it is never written.
    [JsonPropertyName("cpuAbove85Seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LegacyCpuAbove85Seconds
    {
        get => null;
        set { if (value is { } seconds) CpuAboveThresholdSeconds = seconds; }
    }
    public double? TemperaturePeakCelsius { get; set; }
    public DateTimeOffset? TemperaturePeakAtUtc { get; set; }
    public string? TemperaturePeakZone { get; set; }
    public double ThermalObservedSeconds { get; set; }
    public double ThermalThrottledSeconds { get; set; }

    public HourlyPeak ToResponse(bool isPartial) => new(HourStartUtc, isPartial,
        Cpu.AveragePercent, Cpu.PeakPercent, Cpu.PeakAtUtc, Cpu.ObservedSeconds,
        CpuThresholdPercent, CpuAboveThresholdSeconds, Memory.AveragePercent, Memory.PeakPercent, Memory.PeakAtUtc, Memory.ObservedSeconds,
        TemperaturePeakCelsius, TemperaturePeakAtUtc, TemperaturePeakZone, ThermalObservedSeconds,
        ThermalObservedSeconds > 0 ? ThermalThrottledSeconds : null);

    public bool IsValid() => HourStartUtc == HourlyHistory.HourStart(HourStartUtc) && Cpu.IsValid() && Memory.IsValid() &&
        CpuThresholdPercent is > 0 and < 100 && ValidDuration(CpuAboveThresholdSeconds, Cpu.ObservedSeconds) && ValidDuration(ThermalObservedSeconds, 3600) &&
        ValidDuration(ThermalThrottledSeconds, ThermalObservedSeconds) &&
        (TemperaturePeakCelsius is not { } temperature || double.IsFinite(temperature));

    private static bool ValidDuration(double seconds, double max) => seconds >= 0 && seconds <= max + 0.000001;
}

internal readonly record struct UsageTotals(double WeightedPercentSeconds, double ObservedSeconds, double? PeakPercent,
    DateTimeOffset? PeakAtUtc)
{
    [JsonIgnore]
    public double? AveragePercent => ObservedSeconds > 0 ? WeightedPercentSeconds / ObservedSeconds : null;

    public UsageTotals AddPeak(double? percent, DateTimeOffset timestamp) =>
        percent is not null && (PeakPercent is null || percent > PeakPercent)
            ? this with { PeakPercent = percent, PeakAtUtc = timestamp }
            : this;

    public UsageTotals AddInterval(double percent, double seconds) => this with
    {
        WeightedPercentSeconds = WeightedPercentSeconds + (percent * seconds),
        ObservedSeconds = ObservedSeconds + seconds
    };

    public bool IsValid() => ObservedSeconds is >= 0 and <= 3600.000001 && WeightedPercentSeconds >= 0 &&
        WeightedPercentSeconds <= (ObservedSeconds * 100) + 0.000001 && PeakPercent is null or >= 0 and <= 100;
}

internal sealed record HourlyPeak(DateTimeOffset HourStartUtc, bool IsPartial, double? CpuAveragePercent,
    double? CpuPeakPercent, DateTimeOffset? CpuPeakAtUtc, double CpuObservedSeconds,
    double CpuThresholdPercent, double CpuAboveThresholdSeconds,
    double? MemoryAveragePercent, double? MemoryPeakPercent, DateTimeOffset? MemoryPeakAtUtc, double MemoryObservedSeconds,
    double? TemperaturePeakCelsius, DateTimeOffset? TemperaturePeakAtUtc, string? TemperaturePeakZone,
    double ThermalObservedSeconds, double? ThermalThrottledSeconds);

internal sealed record HourlyPeaksResponse(string Hostname, string StorageStatus, HourlyPeak[] Hours);

internal sealed record HourlyCheckpoint(int Version, Dictionary<string, HourBucket[]> Nodes);

internal sealed record HistorySnapshot(long Revision, HourlyCheckpoint Checkpoint);
