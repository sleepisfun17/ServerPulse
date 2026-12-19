using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class NodeAlerts(string hostname, TimeProvider clock, AlertOptions? alertOptions = null)
{
    private const string Offline = "nodeOffline";
    private const string Cpu = "highCpu";
    private const string Memory = "highMemory";
    private const string Disk = "driveCapacity";
    private const string Service = "serviceStopped";

    private AlertOptions _options = alertOptions ?? new AlertOptions();
    private readonly Dictionary<(string Type, string? Subject), ActiveAlert> _active = [];
    private Dictionary<string, int> _stoppedReadings = new(StringComparer.OrdinalIgnoreCase);
    private long? _cpuCandidateSince;
    private long? _memoryCandidateSince;
    private DateTimeOffset? _lastSampleUtc;

    public AlertOptions Options => _options;

    public void SetOptions(AlertOptions options) => _options = options;

    public IEnumerable<ActiveAlert> Active => _active.Values;

    public void OnAvailability(bool offline, bool reportOffline, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        if (offline)
        {
            BreakContinuity();
            if (reportOffline)
                SetActive(Offline, null, true, utc, transitions);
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
                if (disk.UsedPercent > _options.Drive.RaisePercent)
                    SetActive(Disk, disk.Drive, true, utc, transitions);
                else if (disk.UsedPercent <= _options.Drive.ClearPercent)
                    SetActive(Disk, disk.Drive, false, utc, transitions);
            }
        }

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
            SetActive(type, null, !active, utc, transitions);
            candidateSince = null;
        }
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
    }

    private void SetActive(string type, string? subject, bool raised, DateTimeOffset utc,
        List<AlertTransition> transitions)
    {
        var key = (type, subject?.ToUpperInvariant());
        if (raised)
        {
            if (_active.ContainsKey(key))
                return;
            var id = $"{hostname}/{type}/{key.Item2}";
            var alert = new ActiveAlert(id, hostname, type, subject, utc);
            _active.Add(key, alert);
            transitions.Add(new AlertTransition("raised", alert, utc));
        }
        else if (_active.Remove(key, out var alert))
        {
            transitions.Add(new AlertTransition("recovered", alert, utc));
        }
    }
}

internal sealed record ActiveAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset StartedAtUtc);

internal sealed record AlertTransition(string Action, ActiveAlert Alert, DateTimeOffset OccurredAtUtc);
