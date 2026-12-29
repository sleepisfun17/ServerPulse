using System.Text.Json;

namespace ServerPulse.Hub;

/// <summary>An alert that ended, with how long it lasted.</summary>
/// <param name="Value">The highest reading while it was active; for connection checks the share of failed attempts in percent.</param>
/// <param name="Expected">It began and ended in a pause, or an administrator marked it.</param>
/// <param name="Key">Its number in <see cref="AlertLog"/>; 0 until it is stored there.</param>
/// <param name="Nearby">How many other alerts started around the same time. Only filled in on the history page.</param>
internal sealed record FinishedAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc,
    string? Cause = null, double? Value = null, double? Limit = null, string? Note = null, bool Expected = false, long Key = 0, int Nearby = 0);

/// <summary>Planned work: until it ends, its alerts are recorded as expected and nobody is notified.</summary>
/// <param name="Scope"><see cref="All"/>, <see cref="Checks"/> (every network check) or <see cref="Node"/> (one computer).</param>
internal sealed record AlertPause(string Scope, string? Hostname, DateTimeOffset UntilUtc, string? Note = null)
{
    public const string All = "all";
    public const string Checks = "checks";
    public const string Node = "node";

    public bool Covers(string hostname, string type) => Scope switch
    {
        All => true,
        Checks => AlertCenter.IsNetworkCheck(type),
        _ => !AlertCenter.IsNetworkCheck(type) && hostname.Equals(Hostname, StringComparison.OrdinalIgnoreCase)
    };

    public bool IsFor(string scope, string? hostname) => Scope == scope && string.Equals(Hostname, hostname, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A muted alert. Without an end time the mute lasts until the alert clears.</summary>
internal sealed record MutedAlert(string Id, string Hostname, string Type, string? Subject, DateTimeOffset? UntilUtc);

/// <summary>
/// Everything the Alerts panel shows, with the newest finished alerts. In <c>data/alerts.json</c> the history holds only those that are
/// not in <see cref="AlertLog"/> yet.
/// </summary>
internal sealed record AlertState(ActiveAlert[] Active, MutedAlert[] Muted, FinishedAlert[] History, AlertPause[]? Pauses = null);

/// <summary>
/// The one list of active and muted alerts and pauses of all computers and network checks. It is kept in
/// <c>data/alerts.json</c>, so a Hub restart neither forgets an alert nor reports it again. Finished alerts move on to
/// <see cref="AlertLog"/>. <see cref="NodeStore"/> changes it inside its own lock and calls <see cref="Save"/> outside of it.
/// </summary>
internal sealed class AlertCenter
{
    /// <summary>How many finished alerts wait in memory and in the file when the database cannot take them.</summary>
    public const int MaxWaiting = 100;
    /// <summary>How many finished alerts every browser gets; the history page asks for more.</summary>
    public const int RecentCount = 5;
    public const string PingType = "pingDown";
    public const string ConnectType = "connectFailing";
    public const string OccasionalType = "connectOccasional";
    private readonly object _gate = new();
    private readonly object _saveGate = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private readonly Dictionary<string, ActiveAlert> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MutedAlert> _muted = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AlertPause> _pauses = [];
    // Finished alerts that are not in the database yet, oldest first, and the newest ones that are.
    private readonly List<FinishedAlert> _waiting = [];
    private FinishedAlert[] _stored = [];
    private readonly AlertLog? _log;
    private bool _dirty;
    private bool _saveFailed;

    /// <summary>Alerts of the Hub's own network checks; their "hostname" is the name of a target, not a computer.</summary>
    public static bool IsNetworkCheck(string type) => type is PingType or ConnectType or OccasionalType;

    public AlertCenter(string? path, ILogger logger, AlertLog? log = null)
    {
        _path = path;
        _logger = logger;
        _log = log;
        _stored = log?.Newest(RecentCount) ?? [];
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
            _pauses.AddRange((saved.Pauses ?? []).Where(pause => pause is { Scope: not null }));
            // Up to 3.7.2 this was the whole history, so the first start moves it to the database.
            _waiting.AddRange((saved.History ?? []).Take(MaxWaiting).OrderBy(alert => alert.EndedAtUtc));
            _dirty = _waiting.Count > 0;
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
                return new AlertState([.. _active.Values], [.. _muted.Values],
                    [.. _waiting.Concat(_stored).OrderByDescending(alert => alert.EndedAtUtc).Take(RecentCount)], [.. _pauses]);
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

    /// <summary>Whether an alert of this computer or network check would be recorded as expected.</summary>
    public bool IsPaused(string hostname, string type)
    {
        lock (_gate)
            return PauseOf(hostname, type) is not null;
    }

    /// <summary>Records a raised or recovered alert. False when it is muted or paused and nobody should be notified.</summary>
    public bool Apply(AlertTransition transition)
    {
        var alert = transition.Alert;
        lock (_gate)
        {
            var pause = PauseOf(alert.Hostname, alert.Type);
            var notify = !_muted.TryGetValue(alert.Id, out var mute) && pause is null;
            if (transition.Action == "raised")
            {
                _active[alert.Id] = alert with { Expected = pause is not null, Note = pause?.Note };
            }
            else
            {
                _active.Remove(alert.Id, out var known);
                if (mute is { UntilUtc: null })
                    _muted.Remove(alert.Id);
                _waiting.Add(new FinishedAlert(alert.Id, alert.Hostname, alert.Type, alert.Subject, alert.StartedAtUtc, transition.OccurredAtUtc, alert.Cause,
                    alert.Value, alert.Limit, known?.Note, known?.Expected == true));
                if (_waiting.Count > MaxWaiting)
                    _waiting.RemoveRange(0, _waiting.Count - MaxWaiting);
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
            if (!_active.TryGetValue(alert.Id, out var known))
                return false;
            _active[alert.Id] = alert with { Expected = known.Expected, Note = known.Note };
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

    /// <summary>Starts a pause, or replaces the one with the same scope.</summary>
    public void Pause(AlertPause pause)
    {
        lock (_gate)
        {
            _pauses.RemoveAll(other => other.IsFor(pause.Scope, pause.Hostname));
            _pauses.Add(pause);
            _dirty = true;
        }
    }

    /// <summary>Ends pauses. Null when none matched, otherwise the alerts that began in them, are still active and now count as news.</summary>
    public ActiveAlert[]? EndPauses(Func<AlertPause, bool> filter)
    {
        lock (_gate)
        {
            if (_pauses.RemoveAll(pause => filter(pause)) == 0)
                return null;
            _dirty = true;
            var news = _active.Values.Where(alert => alert.Expected && PauseOf(alert.Hostname, alert.Type) is null).ToArray();
            for (var index = 0; index < news.Length; index++)
                _active[news[index].Id] = news[index] = news[index] with { Expected = false, Note = null };
            return [.. news.Where(alert => !_muted.ContainsKey(alert.Id))];
        }
    }

    // Called inside the lock.
    private AlertPause? PauseOf(string hostname, string type) => _pauses.Find(pause => pause.Covers(hostname, type));

    /// <summary>Ends the mutes that ran out. Null when none did, otherwise the alerts among them that are still active.</summary>
    public ActiveAlert[]? ExpireMutes(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_muted.Count == 0)
                return null;
            // A mute that runs out in a pause goes on until the pause is over, so the alert is reported then.
            var ended = _muted.Values.Where(mute => mute.UntilUtc <= now && PauseOf(mute.Hostname, mute.Type) is null).ToArray();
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

    public AlertHistoryPage? Query(AlertHistoryFilter filter) => _log?.Query(filter);

    /// <summary>Changes or removes entries of the history with <paramref name="change"/>. False when nothing was changed.</summary>
    public bool ChangeHistory(Func<AlertLog, bool> change)
    {
        if (_log is null)
            return false;
        // Save uses the same lock, so it cannot put back the newest entries as they were before.
        lock (_saveGate)
        {
            if (!change(_log))
                return false;
            var stored = _log.Newest(RecentCount);
            lock (_gate)
                _stored = stored;
            return true;
        }
    }

    /// <summary>Moves finished alerts to the database and writes the file when something changed. A failed write is tried again at the next call.</summary>
    public void Save()
    {
        if (_path is null)
            return;
        lock (_saveGate)
        {
            FinishedAlert[] waiting;
            lock (_gate)
            {
                if (!_dirty)
                    return;
                _dirty = false;
                waiting = [.. _waiting];
            }
            var stored = waiting.Length > 0 && _log?.Add(waiting) == true ? _log.Newest(RecentCount) : null;
            AlertState state;
            lock (_gate)
            {
                if (stored is not null)
                {
                    _waiting.RemoveAll(alert => waiting.Contains(alert));
                    _stored = stored;
                }
                state = new AlertState([.. _active.Values], [.. _muted.Values], [.. _waiting.AsEnumerable().Reverse()], [.. _pauses]);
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
