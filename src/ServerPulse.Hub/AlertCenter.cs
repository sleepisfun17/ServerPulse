using System.Text.Json;

namespace ServerPulse.Hub;

/// <summary>An alert that ended, with how long it lasted.</summary>
internal sealed record FinishedAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc,
    string? Cause = null);

/// <summary>A muted alert. Without an end time the mute lasts until the alert clears.</summary>
internal sealed record MutedAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset? UntilUtc);

/// <summary>Everything the Alerts panel shows; also the content of <c>data/alerts.json</c>.</summary>
internal sealed record AlertState(ActiveAlert[] Active, MutedAlert[] Muted, FinishedAlert[] History);

/// <summary>
/// The one list of active, muted and finished alerts of all computers and network checks. It is kept in
/// <c>data/alerts.json</c>, so a Hub restart neither forgets an alert nor reports it again. <see cref="NodeStore"/> changes it
/// inside its own lock and calls <see cref="Save"/> outside of it.
/// </summary>
internal sealed class AlertCenter
{
    public const int MaxHistory = 100;
    public const string PingType = "pingDown";
    public const string ConnectType = "connectFailing";
    public const string OccasionalType = "connectOccasional";
    private readonly object _gate = new();
    private readonly object _saveGate = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ActiveAlert> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MutedAlert> _muted = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FinishedAlert> _history = [];
    private bool _dirty;
    private bool _saveFailed;

    /// <summary>Alerts of the Hub's own network checks; their "hostname" is the name of a target, not a computer.</summary>
    public static bool IsNetworkCheck(string type) => type is PingType or ConnectType or OccasionalType;

    public AlertCenter(string? path, ILogger logger)
    {
        _path = path;
        _logger = logger;
        if (path is null || !File.Exists(path))
            return;
        try
        {
            if (JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.AlertState) is not { } saved)
                return;
            foreach (var alert in saved.Active ?? [])
                _active[alert.Id] = alert;
            foreach (var mute in saved.Muted ?? [])
                _muted[mute.Id] = mute;
            _history.AddRange((saved.History ?? []).Take(MaxHistory));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or ArgumentNullException)
        {
            // Alerts are found again from the next readings, so a damaged file must not stop the Hub.
            logger.LogWarning(exception, "Could not read the saved alerts in {Path}.", path);
        }
    }

    public AlertState State
    {
        get
        {
            lock (_gate)
                return new AlertState([.. _active.Values], [.. _muted.Values], [.. _history]);
        }
    }

    public ActiveAlert[] ActiveOf(string hostname)
    {
        lock (_gate)
            return [.. _active.Values.Where(alert => !IsNetworkCheck(alert.Type) && alert.Hostname.Equals(hostname, StringComparison.OrdinalIgnoreCase))];
    }

    public ActiveAlert? Find(string id)
    {
        lock (_gate)
            return _active.GetValueOrDefault(id);
    }

    /// <summary>Records a raised or recovered alert. False when it is muted and nobody should be notified.</summary>
    public bool Apply(AlertTransition transition)
    {
        var alert = transition.Alert;
        lock (_gate)
        {
            var notify = !_muted.TryGetValue(alert.Id, out var mute);
            if (transition.Action == "raised")
            {
                _active[alert.Id] = alert;
            }
            else
            {
                _active.Remove(alert.Id);
                if (mute is { UntilUtc: null })
                    _muted.Remove(alert.Id);
                _history.Insert(0, new FinishedAlert(alert.Id, alert.Hostname, alert.Type, alert.Subject, alert.StartedAtUtc, transition.OccurredAtUtc, alert.Cause));
                if (_history.Count > MaxHistory)
                    _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            }
            _dirty = true;
            return notify;
        }
    }

    /// <summary>Replaces an active alert, for example when its cause became clearer. False when it is no longer active.</summary>
    public bool Update(ActiveAlert alert)
    {
        lock (_gate)
        {
            if (!_active.ContainsKey(alert.Id))
                return false;
            _active[alert.Id] = alert;
            _dirty = true;
            return true;
        }
    }

    /// <summary>False when the alert is no longer active.</summary>
    public bool Mute(string id, DateTimeOffset? untilUtc)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(id, out var alert))
                return false;
            _muted[id] = new MutedAlert(alert.Id, alert.Hostname, alert.Type, alert.Subject, untilUtc);
            _dirty = true;
            return true;
        }
    }

    public bool Unmute(string id)
    {
        lock (_gate)
        {
            if (!_muted.Remove(id))
                return false;
            _dirty = true;
            return true;
        }
    }

    /// <summary>Ends the mutes that ran out. Null when none did, otherwise the alerts among them that are still active.</summary>
    public ActiveAlert[]? ExpireMutes(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_muted.Count == 0)
                return null;
            var ended = _muted.Values.Where(mute => mute.UntilUtc <= now).ToArray();
            if (ended.Length == 0)
                return null;
            foreach (var mute in ended)
                _muted.Remove(mute.Id);
            _dirty = true;
            return [.. ended.Where(mute => _active.ContainsKey(mute.Id)).Select(mute => _active[mute.Id])];
        }
    }

    /// <summary>Forgets alerts and mutes nobody watches any more, without calling them recovered. The filter gets the computer or target name, type and id.</summary>
    public bool Drop(Func<string, string, string, bool> filter)
    {
        lock (_gate)
        {
            var ids = _active.Values.Where(alert => filter(alert.Hostname, alert.Type, alert.Id)).Select(alert => alert.Id)
                .Concat(_muted.Values.Where(mute => filter(mute.Hostname, mute.Type, mute.Id)).Select(mute => mute.Id)).ToArray();
            foreach (var id in ids)
            {
                _active.Remove(id);
                _muted.Remove(id);
            }
            _dirty |= ids.Length > 0;
            return ids.Length > 0;
        }
    }

    /// <summary>Writes the file when something changed. A failed write is tried again at the next call.</summary>
    public void Save()
    {
        if (_path is null)
            return;
        lock (_saveGate)
        {
            AlertState state;
            lock (_gate)
            {
                if (!_dirty)
                    return;
                _dirty = false;
                state = State;
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temporary = _path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(state, HubJson.Context.AlertState));
                File.Move(temporary, _path, overwrite: true);
                _saveFailed = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                lock (_gate)
                    _dirty = true;
                if (!_saveFailed)
                    _logger.LogWarning(exception, "Could not save the alerts to {Path}.", _path);
                _saveFailed = true;
            }
        }
    }
}

/// <summary>Sends the alerts of the network checks the same way as those of the computers.</summary>
internal sealed class StoreAlertNotifier(NodeStore store) : INetworkAlertNotifier
{
    public void Enqueue(AlertTransition transition) => store.Publish(transition);

    public void Update(ActiveAlert alert) => store.UpdateAlert(alert);
}
