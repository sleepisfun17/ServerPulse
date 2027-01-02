using System.Threading.Channels;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class NodeStore(IReadOnlyDictionary<string, string> roster, TimeProvider clock, ILogger<NodeStore> logger,
    AlertOptions? alertOptions = null, IAlertNotifier? notifier = null, IReadOnlyDictionary<string, string?>? displayNames = null, IMetricHistory? history = null,
    AlertCenter? alertCenter = null)
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private const int MaxClients = 32;
    private const int ClientQueueCapacity = 32;

    private readonly AlertOptions _options = alertOptions ?? new();
    private readonly TimeSpan _offlineAfter = TimeSpan.FromSeconds((alertOptions ?? new()).OfflineAfterSeconds);
    private readonly TimeSpan _startupGrace = TimeSpan.FromSeconds((alertOptions ?? new()).StartupGraceSeconds);
    private readonly TimeSpan _offlineAlertAfter = TimeSpan.FromSeconds((alertOptions ?? new()).OfflineAlertAfterSeconds);
    private readonly AlertCenter _alerts = alertCenter ?? new AlertCenter(null, logger);
    private readonly object _gate = new();
    private readonly long _startedAt = clock.GetTimestamp();
    private readonly Dictionary<string, Node> _nodes = roster.ToDictionary(
        entry => entry.Key, entry => new Node(entry.Key, entry.Value, clock, alertOptions, alertCenter?.ActiveOf(entry.Key)) { DisplayName = displayNames?.GetValueOrDefault(entry.Key) },
        StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Channel<DashboardEvent>> _clients = [];
    private long _historyRevision;
    private bool _storageAvailable = true;

    public DashboardThresholds DefaultThresholds => DashboardThresholds.From(_options);

    /// <summary>The Agent version a computer last reported, or null when it has not reported one.</summary>
    public string? AgentVersion(string hostname)
    {
        lock (_gate)
            return _nodes.TryGetValue(hostname, out var node) ? node.History.Latest?.Sample.System?.AgentVersion : null;
    }

    public bool IsKnownNode(string hostname)
    {
        lock (_gate)
            return _nodes.ContainsKey(hostname);
    }

    public string CanonicalName(string hostname)
    {
        lock (_gate)
            return _nodes.TryGetValue(hostname, out var node) ? node.Hostname : hostname;
    }

    public void AddNode(string hostname, string role, string? displayName)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(hostname, out var existing))
            {
                existing.DisplayName = displayName;
            }
            else
            {
                existing = new Node(hostname, role, clock, alertOptions) { DisplayName = displayName };
                _nodes[hostname] = existing;
            }
            Broadcast(new DashboardEvent("status", View(existing, clock.GetTimestamp())));
        }
    }

    public void SetAlertThresholds(string hostname, AlertThresholds? thresholds)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(hostname, out var node) && node.Alerts.SetOptions(_options.WithThresholds(thresholds)))
            {
                _alerts.Drop((host, type, _) => type == "nodeOffline" && host.Equals(node.Hostname, StringComparison.OrdinalIgnoreCase));
                BroadcastAlertState();
            }
        }
        _alerts.Save();
    }

    public void SetDisplayName(string hostname, string? displayName) => UpdateMetadata(hostname, displayName, null, updateGroup: false);

    public void SetCanWake(string hostname, bool canWake)
    {
        lock (_gate)
        {
            if (!_nodes.TryGetValue(hostname, out var node) || node.CanWake == canWake)
                return;
            node.CanWake = canWake;
            Broadcast(new DashboardEvent("status", View(node, clock.GetTimestamp())));
        }
    }

    public void UpdateMetadata(string hostname, string? displayName, string? group, bool updateGroup = true)
    {
        lock (_gate)
        {
            if (!_nodes.TryGetValue(hostname, out var node))
                return;
            node.DisplayName = displayName;
            if (updateGroup)
                node.Group = group;
            Broadcast(new DashboardEvent("status", View(node, clock.GetTimestamp())));
        }
    }

    public void SetSortOrders(IReadOnlyDictionary<string, int> orders)
    {
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            foreach (var (hostname, order) in orders)
            {
                if (_nodes.TryGetValue(hostname, out var node))
                {
                    node.SortOrder = order;
                    Broadcast(new DashboardEvent("status", View(node, now)));
                }
            }
        }
    }

    public void RemoveNode(string hostname)
    {
        lock (_gate)
        {
            if (_nodes.Remove(hostname))
            {
                _alerts.Drop((host, type, _) => !AlertCenter.IsNetworkCheck(type) && host.Equals(hostname, StringComparison.OrdinalIgnoreCase));
                if (_alerts.EndPauses(pause => pause.IsFor(AlertPause.Node, hostname)) is not null)
                    BroadcastAlertState();
                Broadcast(new DashboardEvent("roster"));
            }
        }
        _alerts.Save();
    }

    /// <summary>Records an alert of a network check and tells everyone about it.</summary>
    public void Publish(AlertTransition transition)
    {
        List<AlertTransition> transitions = [transition];
        HashSet<AlertTransition> silent;
        lock (_gate)
            silent = BroadcastAlerts(transitions);
        WriteAlertsToLog(transitions, silent);
    }

    /// <summary>Changes the details of an active alert. Nobody is notified again.</summary>
    public void UpdateAlert(ActiveAlert alert)
    {
        lock (_gate)
        {
            if (!_alerts.Update(alert))
                return;
            BroadcastAlertState();
        }
        _alerts.Save();
    }

    public bool MuteAlert(string id, TimeSpan? duration)
    {
        lock (_gate)
        {
            if (!_alerts.Mute(id, duration is { } length ? clock.GetUtcNow() + length : null))
                return false;
            BroadcastAlertState();
        }
        _alerts.Save();
        return true;
    }

    public bool UnmuteAlert(string id)
    {
        lock (_gate)
        {
            if (!_alerts.Unmute(id))
                return false;
            BroadcastAlertState();
        }
        _alerts.Save();
        return true;
    }

    /// <summary>Records alerts as expected, without telling anyone, until the time is up. False when the computer is not known.</summary>
    public bool PauseAlerts(string scope, string? hostname, TimeSpan duration, string? note)
    {
        lock (_gate)
        {
            if (scope == AlertPause.Node && (hostname is null || !_nodes.ContainsKey(hostname)))
                return false;
            _alerts.Pause(new AlertPause(scope, scope == AlertPause.Node ? _nodes[hostname!].Hostname : null, clock.GetUtcNow() + duration, note));
            BroadcastAlertState();
        }
        _alerts.Save();
        return true;
    }

    public bool ResumeAlerts(string scope, string? hostname)
    {
        List<AlertTransition> news = [];
        lock (_gate)
        {
            if (!EndPauses(pause => pause.IsFor(scope, hostname), news))
                return false;
        }
        _alerts.Save();
        foreach (var transition in news)
            notifier?.Enqueue(transition);
        return true;
    }

    // Called inside the lock. A problem that outlasted its pause is news now.
    private bool EndPauses(Func<AlertPause, bool> filter, List<AlertTransition> news)
    {
        if (_alerts.EndPauses(filter) is not { } stillActive)
            return false;
        news.AddRange(stillActive.Select(alert => Named(new AlertTransition("raised", alert, clock.GetUtcNow()))));
        BroadcastAlertState();
        return true;
    }

    public AlertHistoryPage? AlertHistory(AlertHistoryFilter filter) => _alerts.Query(filter);

    /// <summary>Changes or removes entries of the alert history and tells every browser.</summary>
    public bool ChangeAlertHistory(Func<AlertLog, bool> change)
    {
        if (!_alerts.ChangeHistory(change))
            return false;
        lock (_gate)
            BroadcastAlertState();
        return true;
    }

    /// <summary>Forgets the alerts of network checks and computers that no longer exist.</summary>
    public void DropUnwatchedAlerts(IEnumerable<string> checkAlertIds)
    {
        var checks = checkAlertIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            if (_alerts.Drop((host, type, id) => AlertCenter.IsNetworkCheck(type) ? !checks.Contains(id) : !_nodes.ContainsKey(host)))
                BroadcastAlertState();
        }
        _alerts.Save();
    }

    public bool Ingest(MetricSample sample)
    {
        List<AlertTransition> transitions = [];
        HashSet<AlertTransition> silent;
        DateTimeOffset receivedAtForHistory;
        string historyHost;
        lock (_gate)
        {
            if (!_nodes.TryGetValue(sample.Hostname, out var node))
                return false;

            var now = clock.GetTimestamp();
            var receivedAt = clock.GetUtcNow();
            receivedAtForHistory = receivedAt;
            historyHost = node.Hostname;
            var point = ChartPoint.From(sample, receivedAt);
            var continuous = !IsOffline(node, now);
            Prune(node, now);
            if (node.Hourly.Observe(sample, clock, now, receivedAt, continuous))
                _historyRevision++;

            node.LastSeenTimestamp = now;
            node.LastSeenUtc = receivedAt;
            node.Role = sample.NodeRole;
            node.FullName = sample.FullName ?? node.FullName;
            node.WasReportedOnline = true;
            node.WasLatestRetained = true;
            var roles = node.Roles.Capture(sample, receivedAt, now);
            node.History.Add(new ReceivedSample(now, sample, point, roles), clock.TimestampFrequency);
            node.Alerts.OnSample(sample, continuous, now, receivedAt, transitions);
            Broadcast(new DashboardEvent("sample", View(node, now), point));
            silent = BroadcastAlerts(transitions);
        }
        WriteAlertsToLog(transitions, silent);
        history?.Record(historyHost, receivedAtForHistory, sample);
        return true;
    }

    public NodeStatus[] GetNodes()
    {
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            return SnapshotNodes(now);
        }
    }

    public HourlyPeaksResponse? GetHourlyPeaks(string hostname)
    {
        lock (_gate)
        {
            if (!_nodes.TryGetValue(hostname, out var node))
                return null;

            var utc = clock.GetUtcNow();
            if (node.Hourly.Advance(utc))
                _historyRevision++;
            var storage = _storageAvailable ? "ok" : "unavailable";
            return new HourlyPeaksResponse(node.Hostname, storage, node.Hourly.Read(utc));
        }
    }

    public RoleHistoryResponse? GetRoleHistory(string hostname)
    {
        lock (_gate)
        {
            if (!_nodes.TryGetValue(hostname, out var node))
                return null;

            var now = clock.GetTimestamp();
            Prune(node, now);
            return node.History.RoleHistory(node.Hostname, clock, now);
        }
    }

    public HistorySnapshot? CaptureHourlyCheckpoint(long savedRevision)
    {
        lock (_gate)
        {
            if (savedRevision == _historyRevision)
                return null;

            var nodes = _nodes.ToDictionary(entry => entry.Key, entry => entry.Value.Hourly.Checkpoint());
            return new HistorySnapshot(_historyRevision, new HourlyCheckpoint(1, nodes));
        }
    }

    public void RestoreHourlyCheckpoint(HourlyCheckpoint checkpoint)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            foreach (var (hostname, hours) in checkpoint.Nodes)
            {
                if (hours is not null && _nodes.TryGetValue(hostname, out var node))
                    node.Hourly.Restore(hours, now);
            }
            _historyRevision++;
        }
    }

    public void UpdateHistoryStorage(bool available)
    {
        lock (_gate)
            _storageAvailable = available;
    }

    public DashboardSubscription? Subscribe()
    {
        lock (_gate)
        {
            if (_clients.Count >= MaxClients)
                return null;

            var events = Channel.CreateBounded<DashboardEvent>(new BoundedChannelOptions(ClientQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = true
            });
            var nodes = SnapshotNodes(clock.GetTimestamp());
            var history = _nodes.ToDictionary(entry => entry.Key, entry => entry.Value.History.ChartPoints());
            var alerts = _alerts.State;
            _clients.Add(events);
            var thresholds = DashboardThresholds.From(_options);
            return new DashboardSubscription(new DashboardSnapshot(nodes, history, clock.GetUtcNow(), alerts.Active, thresholds, alerts), events);
        }
    }

    public void Unsubscribe(DashboardSubscription subscription)
    {
        lock (_gate)
        {
            _clients.Remove(subscription.Events);
            subscription.Events.Writer.TryComplete();
        }
    }

    public void Sweep(bool heartbeat)
    {
        List<AlertTransition> transitions = [];
        HashSet<AlertTransition> silent;
        List<AlertTransition> unmuted = [];
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            var utc = clock.GetUtcNow();
            foreach (var node in _nodes.Values)
            {
                Prune(node, now);
                if (node.Hourly.Advance(utc))
                    _historyRevision++;
                var offline = IsOffline(node, now);
                var latestRetained = node.History.Latest is not null;
                if ((node.WasReportedOnline && offline) || (node.WasLatestRetained && !latestRetained))
                    Broadcast(new DashboardEvent("status", View(node, now)));

                node.WasReportedOnline = !offline;
                node.WasLatestRetained = latestRetained;
                if (offline)
                {
                    // A computer not seen since the Hub started gets the startup grace as well.
                    var silentFor = clock.GetElapsedTime(node.LastSeenTimestamp ?? _startedAt, now);
                    var report = silentFor >= _offlineAlertAfter && (node.LastSeenTimestamp is not null || silentFor >= _startupGrace);
                    node.Alerts.OnAvailability(true, report, utc, transitions, node.LastSeenUtc);
                }
            }

            silent = BroadcastAlerts(transitions);
            EndPauses(pause => pause.UntilUtc <= utc, unmuted);
            if (_alerts.ExpireMutes(utc) is { } stillActive)
            {
                // The problem outlasted its mute, so it counts as news again.
                unmuted.AddRange(stillActive.Select(alert => Named(new AlertTransition("raised", alert, utc))));
                BroadcastAlertState();
            }
            if (heartbeat)
                Broadcast(DashboardEvent.Heartbeat);
        }
        WriteAlertsToLog(transitions, silent);
        foreach (var transition in unmuted)
            notifier?.Enqueue(transition);
    }

    private NodeStatus[] SnapshotNodes(long now)
    {
        var views = new NodeStatus[_nodes.Count];
        var index = 0;
        foreach (var node in _nodes.Values)
        {
            Prune(node, now);
            views[index++] = View(node, now);
        }

        return views;
    }

    private NodeStatus View(Node node, long now)
    {
        var latest = node.History.Latest?.Sample;
        return new NodeStatus(node.Hostname, node.Role,
            IsOffline(node, now) ? "OFFLINE" : "ONLINE", node.LastSeenUtc, latest, node.DisplayName, node.FullName, node.Group, node.SortOrder,
            DashboardThresholds.From(node.Alerts.Options), node.CanWake);
    }

    private bool IsOffline(Node node, long now) => node.LastSeenTimestamp is not { } lastSeen
        || clock.GetElapsedTime(lastSeen, now) > _offlineAfter;

    private void Prune(Node node, long now) => node.History.RemoveOlderThan(clock, now, Retention);

    private void Broadcast(DashboardEvent update)
    {
        foreach (var client in _clients)
        {
            // A slow reader reconnects and gets a fresh snapshot instead of accumulating an unbounded backlog.
            if (!client.Writer.TryWrite(update))
                client.Writer.TryComplete();
        }
    }

    /// <summary>Records and broadcasts alerts inside the lock. Returns the muted ones, which must not be sent as notifications.</summary>
    private HashSet<AlertTransition> BroadcastAlerts(List<AlertTransition> transitions)
    {
        HashSet<AlertTransition> silent = [];
        for (var index = 0; index < transitions.Count; index++)
        {
            var transition = transitions[index] = Named(transitions[index]);
            if (!_alerts.Apply(transition))
                silent.Add(transition);
            Broadcast(new DashboardEvent("alert", Alert: transition));
        }
        if (transitions.Count > 0)
            BroadcastAlertState();
        return silent;
    }

    private void BroadcastAlertState() => Broadcast(new DashboardEvent("alerts", Alerts: _alerts.State));

    private AlertTransition Named(AlertTransition transition) =>
        !AlertCenter.IsNetworkCheck(transition.Alert.Type) && _nodes.TryGetValue(transition.Alert.Hostname, out var node)
            ? transition with { Name = node.DisplayName ?? node.FullName ?? node.Hostname } : transition;

    private void WriteAlertsToLog(List<AlertTransition> transitions, HashSet<AlertTransition> silent)
    {
        _alerts.Save();
        foreach (var transition in transitions)
        {
            if (!silent.Contains(transition))
                notifier?.Enqueue(transition);
            var alert = transition.Alert;
            var raised = transition.Action == "raised";
            try
            {
                logger.Log(raised ? LogLevel.Warning : LogLevel.Information,
                    new EventId(raised ? 4100 : 4101, "AlertTransition"),
                    "Alert {Action} for {Hostname}: {AlertType} ({Subject}) at {OccurredAtUtc:O}.",
                    transition.Action, alert.Hostname, alert.Type, alert.Cause is { } cause ? $"{alert.Subject}; {ConnectCause.Describe(cause)}" : alert.Subject ?? "node", transition.OccurredAtUtc);
            }
            catch (AggregateException exception)
            {
                // A Windows Event Log access failure must not interrupt ingest or liveness updates.
                Console.Error.WriteLine(exception.Message);
            }
        }
    }

    private sealed class Node(string hostname, string initialRole, TimeProvider clock, AlertOptions? alertOptions, ActiveAlert[]? savedAlerts = null)
    {
        public string Hostname { get; } = hostname;
        public string Role { get; set; } = initialRole;
        public string? DisplayName { get; set; }
        public string? FullName { get; set; }
        public string? Group { get; set; }
        public int? SortOrder { get; set; }
        public bool CanWake { get; set; }
        public long? LastSeenTimestamp { get; set; }
        public DateTimeOffset? LastSeenUtc { get; set; }
        public bool WasReportedOnline { get; set; }
        public bool WasLatestRetained { get; set; }
        public SampleRing History { get; } = new();
        public HourlyHistory Hourly { get; } = new((alertOptions ?? new()).Cpu.RaisePercent);
        public RoleHistoryObservations Roles { get; } = new();
        public NodeAlerts Alerts { get; } = Restored(new NodeAlerts(hostname, clock, alertOptions?.Clone()), savedAlerts);

        private static NodeAlerts Restored(NodeAlerts alerts, ActiveAlert[]? saved)
        {
            alerts.Restore(saved ?? []);
            return alerts;
        }
    }

    private sealed record ReceivedSample(long Timestamp, MetricSample Sample, ChartPoint Point, RoleObservations Roles);

    private sealed class SampleRing
    {
        // One retained sample per elapsed-second bucket, including both edges of the hour window.
        private readonly ReceivedSample?[] _entries = new ReceivedSample?[3601];
        private int _head;
        private int _count;

        public ReceivedSample? Latest => _count == 0 ? null : _entries[IndexOf(_count - 1)];

        public void Add(ReceivedSample item, long ticksPerSecond)
        {
            if (Latest is { } latest && latest.Timestamp / ticksPerSecond == item.Timestamp / ticksPerSecond)
            {
                _entries[IndexOf(_count - 1)] = item with { Roles = item.Roles.MergeFrom(latest.Roles) };
                return;
            }

            if (_count == _entries.Length)
                RemoveOldest();
            _entries[IndexOf(_count++)] = item;
        }

        public void RemoveOlderThan(TimeProvider clock, long now, TimeSpan retention)
        {
            while (_count != 0 && clock.GetElapsedTime(_entries[_head]!.Timestamp, now) > retention)
                RemoveOldest();
        }

        public ChartPoint[] ChartPoints()
        {
            var result = new ChartPoint[_count];
            for (var index = 0; index < result.Length; index++)
                result[index] = _entries[IndexOf(index)]!.Point;
            return result;
        }

        public RoleHistoryResponse RoleHistory(string hostname, TimeProvider clock, long now)
        {
            List<HyperVHistoryPoint> hyperV = [];
            List<SqlHistoryPoint> sql = [];
            List<SmbHistoryPoint> fileServer = [];
            for (var index = 0; index < _count; index++)
            {
                var points = _entries[IndexOf(index)]!.Roles;
                AddRetained(points.HyperV, hyperV);
                AddRetained(points.Sql, sql);
                AddRetained(points.FileServer, fileServer);
            }
            return new RoleHistoryResponse(hostname, hyperV.ToArray(), sql.ToArray(), fileServer.ToArray());

            void AddRetained<T>(RoleObservation<T>? observation, List<T> result)
            {
                if (observation is not null && clock.GetElapsedTime(observation.Timestamp, now) <= Retention)
                    result.Add(observation.Point);
            }
        }

        private int IndexOf(int offset) => (_head + offset) % _entries.Length;

        private void RemoveOldest()
        {
            _entries[_head] = null;
            _head = IndexOf(1);
            _count--;
        }
    }
}

internal sealed class HistoryMaintenance(NodeStore store, TimeProvider clock, ILogger<HistoryMaintenance> logger)
    : RecoverableHubWorker(logger)
{
    protected override async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            ticks = (ticks + 1) % 10;
            store.Sweep(heartbeat: ticks == 0);
        }
    }
}
