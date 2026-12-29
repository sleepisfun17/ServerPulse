using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class NodeAlerts(string hostname, TimeProvider clock, AlertOptions? alertOptions = null)
{
    private const string Offline = "nodeOffline";
    private const string Cpu = "highCpu";
    private const string Memory = "highMemory";
    private const string Disk = "driveCapacity";
    private const string Service = "serviceStopped";
    private const string CpuHot = "cpuTemperature";
    private const string GpuHot = "gpuTemperature";
    private const string DriveHot = "driveTemperature";
    private const string DriveHealth = "driveHealth";
    private const string DriveWear = "driveWear";
    private readonly Dictionary<(string Type, string? Subject), long> _hotSince = [];

    private AlertOptions _options = alertOptions ?? new AlertOptions();
    private readonly Dictionary<(string Type, string? Subject), ActiveAlert> _active = [];
    private Dictionary<string, int> _stoppedReadings = new(StringComparer.OrdinalIgnoreCase);
    private long? _cpuCandidateSince;
    private long? _memoryCandidateSince;
    private DateTimeOffset? _lastSampleUtc;

    public AlertOptions Options => _options;

    /// <summary>Applies new levels. True when an active offline alert was dropped because this computer may now be off.</summary>
    public bool SetOptions(AlertOptions options)
    {
        _options = options;
        return !options.OfflineAlert && _active.Remove((Offline, null));
    }

    /// <summary>Takes over the alerts that were active before the Hub restarted, so they are neither lost nor raised again.</summary>
    public void Restore(IEnumerable<ActiveAlert> alerts)
    {
        foreach (var alert in alerts)
            _active[(alert.Type, alert.Subject?.ToUpperInvariant())] = alert;
    }

    public IEnumerable<ActiveAlert> Active => _active.Values;

    public void OnAvailability(bool offline, bool reportOffline, DateTimeOffset utc, List<AlertTransition> transitions, DateTimeOffset? lastSeen = null)
    {
        if (offline)
        {
            BreakContinuity();
            if (reportOffline && _options.OfflineAlert)
                SetActive(Offline, null, true, utc, transitions, lastSeen);
        }
        else
        {
            SetActive(Offline, null, false, utc, transitions);
        }
    }

    public void OnSample(MetricSample sample, bool continuous, long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        OnAvailability(false, false, utc, transitions);
        if (!continuous)
            BreakContinuity();

        if (sample.SampledAtUtc == _lastSampleUtc)
            return;
        _lastSampleUtc = sample.SampledAtUtc;

        TrackSustained(Cpu, _options.Cpu, sample.Cpu.UsagePercent, ref _cpuCandidateSince, now, utc, transitions);
        TrackSustained(Memory, _options.Memory, sample.Memory.UsedPercent, ref _memoryCandidateSince, now, utc,
            transitions);

        if (sample.Disks is { } disks)
        {
            ClearMissing(Disk, disks.Select(disk => disk.Drive), utc, transitions);
            foreach (var disk in disks)
            {
                Observe(Disk, disk.Drive, disk.UsedPercent);
                if (disk.UsedPercent > _options.Drive.RaisePercent)
                    SetActive(Disk, disk.Drive, true, utc, transitions, value: disk.UsedPercent, limit: _options.Drive.RaisePercent);
                else if (disk.UsedPercent <= _options.Drive.ClearPercent)
                    SetActive(Disk, disk.Drive, false, utc, transitions);
            }
        }

        CheckTemperatures(sample, now, utc, transitions);
        CheckPhysicalDisks(sample, now, utc, transitions);

        ClearMissing(Service, sample.Services.Select(service => service.Name), utc, transitions);
        var currentlyStopped = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in sample.Services)
        {
            if (service.Status == "Stopped")
            {
                var readings = _stoppedReadings.GetValueOrDefault(service.Name) + 1;
                currentlyStopped[service.Name] = readings;
                if (readings >= _options.ServiceStoppedReadings)
                    SetActive(Service, service.Name, true, utc, transitions);
            }
            else if (service.Status == "Running")
            {
                SetActive(Service, service.Name, false, utc, transitions);
            }
        }
        _stoppedReadings = currentlyStopped;
    }

    private void TrackSustained(string type, SustainedAlertOptions threshold, double? value, ref long? candidateSince,
        long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        Observe(type, null, value);
        var active = _active.ContainsKey((type, null));
        var meetsCondition = active ? value <= threshold.ClearPercent : value > threshold.RaisePercent;
        if (!meetsCondition)
        {
            candidateSince = null;
            return;
        }

        candidateSince ??= now;
        var seconds = active ? threshold.ClearAfterSeconds : threshold.RaiseAfterSeconds;
        if (clock.GetElapsedTime(candidateSince.Value, now) >= TimeSpan.FromSeconds(seconds))
        {
            SetActive(type, null, !active, utc, transitions, value: value, limit: threshold.RaisePercent);
            candidateSince = null;
        }
    }

    // A missing reading says nothing: it neither raises nor clears an alert.
    private void CheckTemperatures(MetricSample sample, long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        var sensors = sample.System?.Sensors?.Where(sensor => sensor.Kind == "CPU").ToArray() ?? [];
        var package = sensors.FirstOrDefault(sensor => sensor.Name.Contains("package", StringComparison.OrdinalIgnoreCase)
            || sensor.Name.Contains("tctl", StringComparison.OrdinalIgnoreCase) || sensor.Name.Contains("tdie", StringComparison.OrdinalIgnoreCase))
            ?? sensors.FirstOrDefault();
        TrackTemperature(CpuHot, null, _options.CpuTemperature, package?.Celsius, now, utc, transitions);

        if (sample.Gpus is not { } gpus)
            return;
        var names = gpus.Select((gpu, index) => gpus.Take(index).Count(other => other.Name == gpu.Name) is var earlier and > 0
            ? $"{gpu.Name} #{earlier + 1}" : gpu.Name).ToArray();
        ClearMissing(GpuHot, names, utc, transitions);
        for (var index = 0; index < gpus.Length; index++)
            TrackTemperature(GpuHot, names[index], _options.GpuTemperature, gpus[index].TemperatureCelsius, now, utc, transitions);
    }

    private void CheckPhysicalDisks(MetricSample sample, long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        if (sample.PhysicalDisks is not { } disks)
            return;
        // Two drives of one model are told apart by their disk number.
        static string Name(PhysicalDiskMetrics disk) => $"{disk.Name} #{disk.Id}";
        foreach (var type in new[] { DriveHot, DriveHealth, DriveWear })
            ClearMissing(type, disks.Select(Name), utc, transitions);
        foreach (var disk in disks)
        {
            var name = Name(disk);
            TrackTemperature(DriveHot, name, IsSolidState(disk) ? _options.SsdTemperature : _options.HddTemperature,
                disk.TemperatureCelsius, now, utc, transitions);
            if (disk.Health is "Warning" or "Unhealthy")
                SetActive(DriveHealth, name, true, utc, transitions);
            else if (disk.Health == "Healthy")
                SetActive(DriveHealth, name, false, utc, transitions);
            if (disk.WearPercent is { } wear)
                SetActive(DriveWear, name, wear >= _options.DriveWearPercent, utc, transitions, value: wear, limit: _options.DriveWearPercent);
        }
    }

    // External drives often report no media type and are usually hard disks, so only a known SSD or an NVMe drive gets the higher limit.
    private static bool IsSolidState(PhysicalDiskMetrics disk) => disk.MediaType is "SSD" or "SCM" || disk.Interface == "NVMe";

    private void TrackTemperature(string type, string? subject, TemperatureAlertOptions limit, double? celsius,
        long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        var key = (type, subject?.ToUpperInvariant());
        Observe(type, subject, celsius);
        var active = _active.ContainsKey(key);
        if (celsius is not { } value || !(active ? value <= limit.ClearCelsius : value > limit.RaiseCelsius))
        {
            _hotSince.Remove(key);
            return;
        }
        if (!_hotSince.TryGetValue(key, out var since))
            _hotSince[key] = since = now;
        if (clock.GetElapsedTime(since, now) < TimeSpan.FromSeconds(active ? limit.ClearAfterSeconds : limit.RaiseAfterSeconds))
            return;
        SetActive(type, subject, !active, utc, transitions, value: value, limit: limit.RaiseCelsius);
        _hotSince.Remove(key);
    }

    // A drive or service that is no longer reported can never report recovery, so close its alert.
    private void ClearMissing(string type, IEnumerable<string> reported, DateTimeOffset utc,
        List<AlertTransition> transitions)
    {
        var present = reported.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = _active.Values.Where(alert => alert.Type == type && !present.Contains(alert.Subject!)).ToArray();
        foreach (var alert in missing)
            SetActive(type, alert.Subject, false, utc, transitions);
    }

    private void BreakContinuity()
    {
        _cpuCandidateSince = null;
        _memoryCandidateSince = null;
        _stoppedReadings.Clear();
        _hotSince.Clear();
    }

    // The history shows how far it went, so an active alert remembers its highest reading.
    private void Observe(string type, string? subject, double? value)
    {
        var key = (type, subject?.ToUpperInvariant());
        if (value is { } reading && _active.TryGetValue(key, out var alert) && !(reading <= alert.Value))
            _active[key] = alert with { Value = reading };
    }

    private void SetActive(string type, string? subject, bool raised, DateTimeOffset utc,
        List<AlertTransition> transitions, DateTimeOffset? since = null, double? value = null, double? limit = null)
    {
        var key = (type, subject?.ToUpperInvariant());
        if (raised)
        {
            if (_active.ContainsKey(key))
                return;
            var id = $"{hostname}/{type}/{key.Item2}";
            var alert = new ActiveAlert(id, hostname, type, subject, since ?? utc, Value: value, Limit: limit);
            _active.Add(key, alert);
            transitions.Add(new AlertTransition("raised", alert, utc));
        }
        else if (_active.Remove(key, out var alert))
        {
            transitions.Add(new AlertTransition("recovered", alert, utc));
        }
    }
}

/// <param name="Cause">Only for connection checks: what kind of drop it looks like, see <see cref="ConnectCause"/>.</param>
/// <param name="Value">The highest reading so far; for connection checks the share of failed attempts in percent.</param>
/// <param name="Limit">The level it was raised at.</param>
/// <param name="Expected">It began in a pause that is not over yet. Only <see cref="AlertCenter"/> sets this and the note of that pause.</param>
internal sealed record ActiveAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset StartedAtUtc, string? Cause = null,
    double? Value = null, double? Limit = null, bool Expected = false, string? Note = null);

/// <param name="Name">The name people know the computer by, for notifications.</param>
internal sealed record AlertTransition(string Action, ActiveAlert Alert, DateTimeOffset OccurredAtUtc, string? Name = null);
