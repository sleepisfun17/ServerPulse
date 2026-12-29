using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ServerPulse.Hub;

internal sealed class ConnectOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 15;
    public int TimeoutSeconds { get; set; } = 3;
    /// <summary>An alert starts when <see cref="RaiseFailures"/> of the last <see cref="WindowAttempts"/> attempts failed. They need not be consecutive.</summary>
    public int WindowAttempts { get; set; } = 10;
    public int RaiseFailures { get; set; } = 3;
    /// <summary>The alert ends after this many successes in a row.</summary>
    public int ClearSuccesses { get; set; } = 10;
    /// <summary>
    /// A second alert covers drops too far apart for the first one: at least this share of all attempts to internet targets within
    /// <see cref="OccasionalMinutes"/> failed or was slow. 0 turns it off.
    /// </summary>
    public double OccasionalPercent { get; set; } = 3;
    /// <summary>The time the second alert looks back, and how long it must stay quiet before that alert ends.</summary>
    public int OccasionalMinutes { get; set; } = 30;
    /// <summary>Windows repeats an unanswered first packet after about a second, so a connection this slow lost one.</summary>
    public int SlowMilliseconds { get; set; } = 900;

    public void Validate()
    {
        if (IntervalSeconds is < 5 or > 3600)
            throw new InvalidOperationException("Hub:Connect:IntervalSeconds must be between 5 and 3600.");
        // An attempt always ends before the next one starts, so a target never has two connections open.
        if (TimeoutSeconds < 1 || TimeoutSeconds >= IntervalSeconds)
            throw new InvalidOperationException("Hub:Connect:TimeoutSeconds must be at least 1 and less than IntervalSeconds.");
        if (WindowAttempts is < 1 or > 100 || RaiseFailures < 1 || RaiseFailures > WindowAttempts)
            throw new InvalidOperationException("Hub:Connect requires WindowAttempts 1-100 and RaiseFailures between 1 and WindowAttempts.");
        if (ClearSuccesses is < 1 or > 100)
            throw new InvalidOperationException("Hub:Connect:ClearSuccesses must be between 1 and 100.");
        if (OccasionalPercent is not (>= 0 and <= 100))
            throw new InvalidOperationException("Hub:Connect:OccasionalPercent must be between 0 and 100.");
        if (OccasionalMinutes is < 10 or > 60)
            throw new InvalidOperationException("Hub:Connect:OccasionalMinutes must be between 10 and 60.");
        if (SlowMilliseconds < 100)
            throw new InvalidOperationException("Hub:Connect:SlowMilliseconds must be at least 100.");
    }
}

/// <param name="Address">IP address and port, for example <c>1.1.1.1:443</c> or <c>[fd12::1]:443</c>. Never a host name.</param>
internal sealed record ConnectTarget(string Id, string Name, string Address);

internal sealed record ConnectFile(int Version, ConnectTarget[] Targets);

/// <param name="Failure">Null when the connection opened, otherwise one of <see cref="ConnectFailure"/>.</param>
internal sealed record ConnectPoint(long T, double? Ms, string? Failure);

/// <param name="Failures">Failed attempts among the last <paramref name="Attempts"/> (at most the alert window).</param>
/// <param name="Failing">True while the alert of this target is active.</param>
/// <param name="Occasional">True while the alert for occasional drops is active and this target had some.</param>
/// <param name="Recent">What happened within the time that alert looks back.</param>
internal sealed record ConnectState(string Id, string Name, string Address, bool? Up, double? ConnectMs, int Failures, int Attempts,
    bool Failing, string? LastFailure, DateTimeOffset? LastFailureUtc, DateTimeOffset? CheckedUtc, ConnectPoint[] Points,
    bool Occasional, ConnectRecent Recent);

/// <param name="Slow">Connected, but only after a lost packet.</param>
internal sealed record ConnectRecent(int Minutes, int Attempts, int Failed, int Slow);

/// <summary>Why an attempt failed. The names are also the last part of the history keys and are translated by the dashboard.</summary>
internal static class ConnectFailure
{
    public const string Timeout = "timeout";
    public const string Refused = "refused";
    public const string Unreachable = "unreachable";
    /// <summary>The Hub computer itself had no free port or buffer (10048, 10055): nothing was sent to the network.</summary>
    public const string LocalPorts = "localPorts";
    public const string Other = "other";

    public static readonly string[] All = [Timeout, Refused, Unreachable, LocalPorts, Other];

    public static string From(SocketError error) => error switch
    {
        SocketError.TimedOut => Timeout,
        SocketError.ConnectionRefused => Refused,
        SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown or SocketError.HostDown => Unreachable,
        SocketError.AddressAlreadyInUse or SocketError.NoBufferSpaceAvailable => LocalPorts,
        _ => Other
    };
}

internal readonly record struct ConnectResult(double? Ms, string? Failure);

internal interface IConnector
{
    Task<ConnectResult> ConnectAsync(IPEndPoint address, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Opens one new TCP connection and closes it. Every call has its own socket and Windows picks the source port, so a router
/// (NAT) has to create a new session each time. Windows itself repeats an unanswered first packet after about a second.
/// </summary>
internal sealed class TcpConnector(ILogger<TcpConnector> logger) : IConnector
{
    public async Task<ConnectResult> ConnectAsync(IPEndPoint address, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            var started = Stopwatch.GetTimestamp();
            await socket.ConnectAsync(address, limit.Token);
            return new ConnectResult(Stopwatch.GetElapsedTime(started).TotalMilliseconds, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ConnectResult(null, ConnectFailure.Timeout);
        }
        catch (SocketException exception)
        {
            var failure = ConnectFailure.From(exception.SocketErrorCode);
            if (failure is ConnectFailure.LocalPorts or ConnectFailure.Other)
                logger.LogDebug("Connecting to {Address} failed with Windows socket error {Code}.", address, exception.ErrorCode);
            return new ConnectResult(null, failure);
        }
    }
}

/// <summary>The list of targets, kept in <c>data/connect-targets.json</c>. Until the first change there is no file and the defaults apply.</summary>
internal sealed class ConnectTargets
{
    public const int MaxTargets = 10;
    // Fixed ids, so the history of the defaults stays together before the file exists.
    private static readonly ConnectTarget[] Defaults =
        [new("cloudflare", "Cloudflare", "1.1.1.1:443"), new("google", "Google", "8.8.8.8:443")];
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly bool _allowAny;
    private readonly List<ConnectTarget> _targets = [];

    public ConnectTargets(string? path, bool allowAnyAddress = false)
    {
        _path = path;
        _allowAny = allowAnyAddress;
        if (path is null || !File.Exists(path))
        {
            _targets.AddRange(Defaults);
            return;
        }
        var file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.ConnectFile);
        _targets.AddRange((file?.Targets ?? []).Where(target =>
            Parse(target.Address) is { } address && PingPolicy.IsAllowed(address.Address, allowAnyAddress)));
    }

    public IReadOnlyList<ConnectTarget> All
    {
        get { lock (_gate) return _targets.ToArray(); }
    }

    public static IPEndPoint? Parse(string? address) =>
        address is { Length: <= 64 } && IPEndPoint.TryParse(address, out var parsed) && parsed.Port > 0 ? parsed : null;

    public string? Add(string? name, string? address, out ConnectTarget? created)
    {
        created = null;
        if (!PingPolicy.IsValidName(name))
            return "Use a name of 1 to 40 characters.";
        if (Parse(address) is not { } parsed)
            return "Enter an IP address and a port, for example 1.1.1.1:443.";
        if (!PingPolicy.IsAllowed(parsed.Address, _allowAny))
            return PingPolicy.NotAllowed;
        var normalized = parsed.ToString();
        lock (_gate)
        {
            if (_targets.Count >= MaxTargets)
                return $"At most {MaxTargets} targets.";
            if (_targets.Any(target => target.Address == normalized))
                return "That address is already monitored.";
            created = new ConnectTarget(Guid.NewGuid().ToString("N")[..8], name!, normalized);
            _targets.Add(created);
            Save();
        }
        return null;
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (_targets.RemoveAll(target => target.Id == id) == 0)
                return false;
            Save();
            return true;
        }
    }

    private void Save()
    {
        if (_path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new ConnectFile(1, [.. _targets]), HubJson.Context.ConnectFile));
        File.Move(temporary, _path, overwrite: true);
    }
}

/// <summary>What kind of drop it looks like. The names are stored with the alert and translated by the dashboard.</summary>
internal static class ConnectCause
{
    public const string LocalPorts = "localPorts";
    public const string LocalNetwork = "localNetwork";
    public const string InternetDown = "internetDown";
    public const string NewConnections = "newConnections";
    public const string OneTarget = "oneTarget";
    public const string Unknown = "unknown";
    // Only for occasional drops, where pings are not dead but may lose packets too.
    public const string LocalLoss = "localLoss";
    public const string InternetLoss = "internetLoss";
    public const string OnlyNew = "onlyNew";

    /// <summary>English text for notifications.</summary>
    public static string Describe(string cause) => cause switch
    {
        LocalPorts => "Problem on the Hub computer: it ran out of local ports or network buffers",
        LocalNetwork => "Local network problem: the router does not answer pings",
        InternetDown => "Internet line down: the router answers, but internet pings and new connections fail",
        NewConnections => "New connections failing: pings still work, but new connections to every target fail",
        OneTarget => "Probably this target: other new connections work",
        LocalLoss => "Local network: pings to the router are lost too",
        InternetLoss => "Internet line: pings to the internet are lost too",
        OnlyNew => "Only new connections are affected, pings are not: the router or the provider may be short of sessions or ports",
        _ => "Unclear: there is no recent ping of the router or of an internet address to compare with"
    };

    /// <param name="localPorts">One of the recent failures was a lack of ports or buffers.</param>
    /// <param name="everyTargetFails">All comparable targets fail, not just this one. Null when another one has not been tried yet.</param>
    /// <param name="routerAnswers">Null when the router is not pinged.</param>
    /// <param name="internetAnswers">Null when no internet address is pinged.</param>
    public static string Judge(bool localPorts, bool? everyTargetFails, bool? routerAnswers, bool? internetAnswers) =>
        localPorts ? LocalPorts
        : routerAnswers == false ? LocalNetwork
        : everyTargetFails == false ? OneTarget
        : everyTargetFails is null ? Unknown
        : internetAnswers == true ? NewConnections
        : internetAnswers == false && routerAnswers == true ? InternetDown
        : Unknown;

    /// <summary>The same for occasional drops. "Clean" means that hardly any ping was lost; null when there are no pings to compare with.</summary>
    public static string JudgeOccasional(bool localPorts, bool onlyOneTarget, bool? routerClean, bool? internetClean) =>
        localPorts ? LocalPorts
        : routerClean == false ? LocalLoss
        : onlyOneTarget ? OneTarget
        : internetClean == false ? InternetLoss
        : internetClean == true ? OnlyNew
        : Unknown;

    /// <summary>A vaguer finding never replaces a clear one while the alert lasts.</summary>
    public static string Refine(string? known, string found) =>
        known is null or Unknown || found is not (OneTarget or Unknown) || (known == OneTarget && found == OneTarget) ? found : known;
}

/// <summary>Alerts whose likely cause can become clearer while they are active.</summary>
internal interface INetworkAlertNotifier : IAlertNotifier
{
    /// <summary>Changes the cause of an active alert without notifying again.</summary>
    void Update(ActiveAlert alert);
}

/// <summary>
/// Opens a new TCP connection to every target on its own schedule. Pings can keep working through an existing NAT session while
/// new sessions fail; this check sees that. Failures come and go, so the alert counts them within the last attempts.
/// </summary>
internal sealed class ConnectWorker(ConnectTargets targets, ConnectOptions options, IConnector connector, TimeProvider clock,
    INetworkAlertNotifier notifier, ILogger<ConnectWorker> logger, Func<IReadOnlyList<PingState>>? pings = null,
    HistoryStore? history = null, AlertCenter? alerts = null, Func<IReadOnlyCollection<IPAddress>>? gateways = null)
    : RecoverableHubWorker(logger)
{
    public const string HistoryHost = "connect";
    /// <summary>One alert for all internet targets: they share the line, and together they show a pattern sooner.</summary>
    public const string OccasionalId = "connect-occasional";
    // Problems in fewer different minutes are a short disturbance, not a pattern.
    private const int OccasionalSpreadMinutes = 5;
    // Pings count as clean below this mean loss in percent.
    private const double CleanLoss = 1;
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly Func<IReadOnlyCollection<IPAddress>> _gateways = gateways ?? DefaultGateways;
    private readonly object _gate = new();
    private readonly Dictionary<string, Track> _tracks = [];
    private ActiveAlert? _occasional = alerts?.Find(OccasionalId);

    private sealed class Track
    {
        public DateTimeOffset Due;
        public bool Busy;
        public ConnectResult? Last;
        public DateTimeOffset? Checked;
        public string? LastFailure;
        public DateTimeOffset? LastFailureAt;
        public int Successes;
        public ActiveAlert? Alert;
        /// <summary>The attempts since the first failure of the alert, and how many of them failed.</summary>
        public int AlertAttempts;
        public int AlertFailures;
        public readonly Queue<(DateTimeOffset At, string? Failure)> Window = new();
        public readonly Queue<ConnectPoint> Points = new();
        /// <summary>The attempts the alert for occasional drops looks at: those that the alert of this target does not cover.</summary>
        public readonly List<(DateTimeOffset At, bool Problem, string? Failure)> Recent = [];
        /// <summary>The last failed or slow attempt, or the start of the check.</summary>
        public DateTimeOffset QuietSince;

        public int Failures => Window.Count(attempt => attempt.Failure is not null);
    }

    public static string AlertId(string targetId) => $"connect/{targetId}";

    public static bool IsInternet(ConnectTarget target) => !PingPolicy.IsLocal(ConnectTargets.Parse(target.Address)!.Address);

    public static string[] HistoryKeys(string targetId) =>
        [$"connect:{targetId}:ms", $"connect:{targetId}:fail", .. ConnectFailure.All.Select(failure => $"connect:{targetId}:{failure}")];

    public IReadOnlyList<ConnectState> States()
    {
        if (!options.Enabled)
            return [];
        var since = (clock.GetUtcNow() - TimeSpan.FromMinutes(options.OccasionalMinutes)).ToUnixTimeSeconds();
        lock (_gate)
        {
            return [.. targets.All.Select(target =>
            {
                _tracks.TryGetValue(target.Id, out var track);
                var points = track?.Points.Where(point => point.T >= since).ToArray() ?? [];
                var recent = new ConnectRecent(options.OccasionalMinutes, points.Length, points.Count(point => point.Failure is not null),
                    points.Count(point => point.Ms >= options.SlowMilliseconds));
                return new ConnectState(target.Id, target.Name, target.Address, track?.Last is { } last ? last.Failure is null : null,
                    track?.Last?.Ms, track?.Failures ?? 0, track?.Window.Count ?? 0, track?.Alert is not null, track?.LastFailure,
                    track?.LastFailureAt, track?.Checked, track is null ? [] : [.. track.Points],
                    _occasional is not null && IsInternet(target) && recent.Failed + recent.Slow > 0, recent);
            })];
        }
    }

    protected override async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
            StartDue(stoppingToken);
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Starts the attempts that are due and returns them. Nobody waits for them here, so a slow target delays no other.</summary>
    internal Task[] StartDue(CancellationToken cancellationToken)
    {
        var current = targets.All;
        var now = clock.GetUtcNow();
        var interval = TimeSpan.FromSeconds(options.IntervalSeconds);
        List<ConnectTarget> due = [];
        lock (_gate)
        {
            foreach (var stale in _tracks.Keys.Where(id => current.All(target => target.Id != id)).ToArray())
                _tracks.Remove(stale);
            // Without an internet target the alert is dropped from the list as well, see AdminApi.CheckAlertIds.
            if (!current.Any(IsInternet))
                _occasional = null;
            for (var index = 0; index < current.Count; index++)
            {
                var target = current[index];
                if (!_tracks.TryGetValue(target.Id, out var track))
                {
                    // Spread over the interval instead of opening every connection at once. An alert from before a Hub restart goes on.
                    _tracks[target.Id] = track = new Track { Due = now + interval * index / current.Count, Alert = alerts?.Find(AlertId(target.Id)), QuietSince = now };
                }
                // A clock that was set back must not pause the check.
                if (track.Due > now + interval)
                    track.Due = now;
                if (track.Busy || track.Due > now)
                    continue;
                track.Busy = true;
                track.Due = track.Due + interval > now ? track.Due + interval : now + interval;
                due.Add(target);
            }
        }
        return [.. due.Select(target => AttemptAsync(target, cancellationToken))];
    }

    private async Task AttemptAsync(ConnectTarget target, CancellationToken cancellationToken)
    {
        try
        {
            var result = await connector.ConnectAsync(ConnectTargets.Parse(target.Address)!, TimeSpan.FromSeconds(options.TimeoutSeconds), cancellationToken);
            Finish(target, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "The connection check of {Name} failed unexpectedly.", target.Name);
        }
        finally
        {
            lock (_gate)
            {
                if (_tracks.TryGetValue(target.Id, out var track))
                    track.Busy = false;
            }
        }
    }

    private void Finish(ConnectTarget target, ConnectResult result)
    {
        var now = clock.GetUtcNow();
        AlertTransition? transition = null;
        AlertTransition? occasional = null;
        ActiveAlert? updated = null;
        ActiveAlert? occasionalUpdate = null;
        lock (_gate)
        {
            // The target can be removed while its answer is awaited.
            if (!_tracks.TryGetValue(target.Id, out var track) || targets.All.All(current => current.Id != target.Id))
                return;
            track.Last = result;
            track.Checked = now;
            track.Points.Enqueue(new ConnectPoint(now.ToUnixTimeSeconds(), result.Ms, result.Failure));
            while (track.Points.Count > 0 && now.ToUnixTimeSeconds() - track.Points.Peek().T > Retention.TotalSeconds)
                track.Points.Dequeue();
            // What happens in a pause is expected. Remembering it would raise the alert for occasional drops after the pause.
            var paused = alerts?.IsPaused(target.Name, AlertCenter.ConnectType) == true;
            var problem = !paused && (result.Failure is not null || result.Ms >= options.SlowMilliseconds);
            if (problem)
                track.QuietSince = now;
            var covered = track.Alert is not null;
            track.Window.Enqueue((now, result.Failure));
            while (track.Window.Count > options.WindowAttempts)
                track.Window.Dequeue();

            // An alert from before a restart keeps its share: only a part of its attempts is known here.
            if (track is { Alert: { } ongoing, AlertAttempts: > 0 })
            {
                track.AlertAttempts++;
                // Only up to the last failure: the good attempts that end the alert say nothing about how bad it was.
                if (result.Failure is not null)
                    track.Alert = ongoing with { Value = Math.Round(++track.AlertFailures * 100.0 / track.AlertAttempts, 1) };
            }
            if (result.Failure is null)
            {
                track.Successes++;
                if (track.Alert is { } ended && track.Successes >= options.ClearSuccesses)
                {
                    transition = new AlertTransition("recovered", ended, now);
                    track.Alert = null;
                    track.AlertAttempts = 0;
                    // Failures the ended alert already covered must not start the next one.
                    track.Window.Clear();
                }
            }
            else
            {
                track.Successes = 0;
                (track.LastFailure, track.LastFailureAt) = (result.Failure, now);
                if (track.Alert is { } active)
                {
                    var cause = ConnectCause.Refine(active.Cause, Judge(target, track));
                    if (cause != active.Cause)
                        track.Alert = updated = active with { Cause = cause };
                }
                else if (track.Failures >= options.RaiseFailures)
                {
                    var since = track.Window.SkipWhile(attempt => attempt.Failure is null).ToArray();
                    (track.AlertAttempts, track.AlertFailures) = (since.Length, track.Failures);
                    track.Alert = new ActiveAlert(AlertId(target.Id), target.Name, AlertCenter.ConnectType, target.Address, since[0].At, Judge(target, track),
                        Value: Math.Round(track.AlertFailures * 100.0 / track.AlertAttempts, 1));
                    transition = new AlertTransition("raised", track.Alert, now);
                    // From here on this is an outage with its own alert, so its failures are not occasional drops as well.
                    covered = true;
                    track.Recent.RemoveAll(attempt => attempt.At >= track.Alert.StartedAtUtc);
                }
            }

            if (!covered && !paused)
                track.Recent.Add((now, problem, result.Failure));
            if (IsInternet(target))
                (occasional, occasionalUpdate) = CheckOccasional(now, problem, covered);
        }

        List<(string Key, double? Value)> values = [($"connect:{target.Id}:ms", result.Ms), ($"connect:{target.Id}:fail", result.Failure is null ? 0 : 100)];
        // Written only when it happens; the row's count is then the number of failures with this reason.
        if (result.Failure is { } reason)
            values.Add(($"connect:{target.Id}:{reason}", 100));
        history?.RecordValues(HistoryHost, now, values);
        if (transition is not null)
            notifier.Enqueue(transition);
        if (updated is not null)
            notifier.Update(updated);
        if (occasional is not null)
            notifier.Enqueue(occasional);
        if (occasionalUpdate is not null)
            notifier.Update(occasionalUpdate);
    }

    // Called inside the lock after every attempt to an internet target.
    private (AlertTransition? Transition, ActiveAlert? Update) CheckOccasional(DateTimeOffset now, bool problem, bool covered)
    {
        var since = now - TimeSpan.FromMinutes(options.OccasionalMinutes);
        var internet = targets.All.Where(IsInternet).Select(target => (Target: target, Track: _tracks.GetValueOrDefault(target.Id)))
            .Where(entry => entry.Track is not null).Select(entry => (entry.Target, Track: entry.Track!)).ToArray();
        foreach (var (_, track) in internet)
            track.Recent.RemoveAll(attempt => attempt.At < since);

        if (!problem)
        {
            // A target with an alert of its own can stay down for days and must not keep this one alive.
            if (_occasional is not { } ended || (options.OccasionalPercent > 0
                && (covered || internet.Any(entry => entry.Track.Alert is null && entry.Track.QuietSince > since))))
                return default;
            _occasional = null;
            return (new AlertTransition("recovered", ended, now), null);
        }

        var attempts = internet.Sum(entry => entry.Track.Recent.Count);
        var problems = internet.SelectMany(entry => entry.Track.Recent.Where(attempt => attempt.Problem)).ToArray();
        if (options.OccasionalPercent <= 0 || problems.Length < attempts * options.OccasionalPercent / 100
            || problems.Select(attempt => attempt.At.ToUnixTimeSeconds() / 60).Distinct().Count() < OccasionalSpreadMinutes)
            return default;

        var affected = internet.Where(entry => entry.Track.Recent.Any(attempt => attempt.Problem)).Select(entry => entry.Target.Address).ToArray();
        var first = problems.Min(attempt => attempt.At);
        var pings = RecentPings(first.ToUnixTimeSeconds() - options.TimeoutSeconds);
        var routers = _gateways();
        var cause = ConnectCause.JudgeOccasional(problems.Any(attempt => attempt.Failure == ConnectFailure.LocalPorts),
            affected.Length == 1 && internet.Count(entry => entry.Track.Recent.Count > 0) > 1,
            AnyClean(pings.Where(ping => routers.Contains(ping.Address))),
            AnyClean(pings.Where(ping => !PingPolicy.IsLocal(ping.Address))));
        var subject = string.Join(", ", affected);
        var share = Math.Round(problems.Length * 100.0 / attempts, 1);
        if (_occasional is { } active)
        {
            if (share > (active.Value ?? 0))
                _occasional = active = active with { Value = share };
            if (active.Cause == cause && active.Subject == subject)
                return default;
            return (null, _occasional = active with { Cause = cause, Subject = subject });
        }
        _occasional = new ActiveAlert(OccasionalId, "Internet", AlertCenter.OccasionalType, subject, first, cause, Value: share);
        return (new AlertTransition("raised", _occasional, now), null);

        static bool? AnyClean(IEnumerable<(IPAddress Address, PingPoint[] Points)> group)
        {
            var list = group.ToArray();
            return list.Length == 0 ? null : list.Any(ping => ping.Points.Average(point => point.Loss) < CleanLoss);
        }
    }

    /// <summary>The pinged addresses with their results since a time; those without any are left out.</summary>
    private (IPAddress Address, PingPoint[] Points)[] RecentPings(long since) =>
        [.. (pings?.Invoke() ?? [])
            .Select(ping => (Address: IPAddress.TryParse(ping.Address, out var address) ? address : null, Points: ping.Points.Where(point => point.T >= since).ToArray()))
            .Where(ping => ping.Address is not null && ping.Points.Length > 0)
            .Select(ping => (ping.Address!, ping.Points))];

    // Called inside the lock.
    private string Judge(ConnectTarget target, Track track)
    {
        var isLocal = PingPolicy.IsLocal(ConnectTargets.Parse(target.Address)!.Address);
        // A target on this network says nothing about the internet line, so an internet target is compared with internet targets only.
        // The others can be an attempt behind this one, so one failure less than the alert needs is enough.
        var enough = Math.Max(1, options.RaiseFailures - 1);
        var others = targets.All
            .Where(other => other.Id != target.Id && (isLocal || !PingPolicy.IsLocal(ConnectTargets.Parse(other.Address)!.Address)))
            .Select(other => _tracks.GetValueOrDefault(other.Id))
            .ToArray();
        bool? everyTargetFails = others.Any(other => other is { Window.Count: > 0 } && other.Failures < enough) ? false
            : others.Any(other => other is not { Window.Count: > 0 }) ? null : true;

        // Only pings from the time of these failures count; one from before them would look fine.
        var since = track.Window.First(attempt => attempt.Failure is not null).At.ToUnixTimeSeconds() - options.TimeoutSeconds;
        var checks = RecentPings(since).Select(ping => (ping.Address, Answers: ping.Points.All(point => point.Loss < 100))).ToArray();
        var routers = _gateways();
        return ConnectCause.Judge(
            track.Window.Any(attempt => attempt.Failure == ConnectFailure.LocalPorts),
            everyTargetFails,
            AnyAnswers(checks.Where(ping => routers.Contains(ping.Address))),
            AnyAnswers(checks.Where(ping => !PingPolicy.IsLocal(ping.Address))));

        static bool? AnyAnswers(IEnumerable<(IPAddress Address, bool Answers)> group)
        {
            var list = group.ToArray();
            return list.Length == 0 ? null : list.Any(ping => ping.Answers);
        }
    }

    private static IReadOnlyCollection<IPAddress> DefaultGateways()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .SelectMany(adapter => adapter.GetIPProperties().GatewayAddresses)
                .Select(gateway => gateway.Address)];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }
}
