using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class NodeAlerts(string hostname, TimeProvider clock)
{
    private const string Offline = "nodeOffline";
    private const string Cpu = "highCpu";
    private const string Disk = "driveCapacity";
    private const string Service = "serviceStopped";

    private readonly Dictionary<(string Type, string? Subject), ActiveAlert> _active = [];
    private HashSet<string> _previousStopped = new(StringComparer.OrdinalIgnoreCase);
    private long? _cpuCandidateSince;
    private DateTimeOffset? _lastSampleUtc;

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

        TrackCpu(sample.Cpu.UsagePercent, now, utc, transitions);
        foreach (var disk in sample.Disks ?? [])
        {
            if (disk.UsedPercent > 85)
                SetActive(Disk, disk.Drive, true, utc, transitions);
            else if (disk.UsedPercent is <= 80)
                SetActive(Disk, disk.Drive, false, utc, transitions);
        }

        var currentlyStopped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var service in sample.Services)
        {
            if (service.Status == "Stopped")
            {
                currentlyStopped.Add(service.Name);
                if (_previousStopped.Contains(service.Name))
                    SetActive(Service, service.Name, true, utc, transitions);
            }
            else if (service.Status == "Running")
            {
                SetActive(Service, service.Name, false, utc, transitions);
            }
        }
        _previousStopped = currentlyStopped;
    }

    private void TrackCpu(double? value, long now, DateTimeOffset utc, List<AlertTransition> transitions)
    {
        var active = _active.ContainsKey((Cpu, null));
        var meetsCondition = active ? value is <= 80 : value is > 85;
        if (!meetsCondition)
        {
            _cpuCandidateSince = null;
            return;
        }

        _cpuCandidateSince ??= now;
        var seconds = active ? 30 : 60;
        if (clock.GetElapsedTime(_cpuCandidateSince.Value, now) >= TimeSpan.FromSeconds(seconds))
        {
            SetActive(Cpu, null, !active, utc, transitions);
            _cpuCandidateSince = null;
        }
    }

    private void BreakContinuity()
    {
        _cpuCandidateSince = null;
        _previousStopped.Clear();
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
