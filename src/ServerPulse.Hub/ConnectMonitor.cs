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
    }
}

/// <param name="Address">IP address and port, for example <c>1.1.1.1:443</c> or <c>[fd12::1]:443</c>. Never a host name.</param>
internal sealed record ConnectTarget(string Id, string Name, string Address);

internal sealed record ConnectFile(int Version, ConnectTarget[] Targets);

/// <param name="Failure">Null when the connection opened, otherwise one of <see cref="ConnectFailure"/>.</param>
internal sealed record ConnectPoint(long T, double? Ms, string? Failure);

/// <param name="Failures">Failed attempts among the last <paramref name="Attempts"/> (at most the alert window).</param>
/// <param name="Failing">True while the alert of this target is active.</param>
internal sealed record ConnectState(string Id, string Name, string Address, bool? Up, double? ConnectMs, int Failures, int Attempts,
    bool Failing, string? LastFailure, DateTimeOffset? LastFailureUtc, DateTimeOffset? CheckedUtc, ConnectPoint[] Points);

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

    /// <summary>English text for notifications.</summary>
    public static string Describe(string cause) => cause switch
    {
        LocalPorts => "Problem on the Hub computer: it ran out of local ports or network buffers",
        LocalNetwork => "Local network problem: the router does not answer pings",
        InternetDown => "Internet line down: the router answers, but internet pings and new connections fail",
        NewConnections => "New connections failing: pings still work, but new connections to every target fail",
        OneTarget => "Probably this target: other new connections work",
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
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly Func<IReadOnlyCollection<IPAddress>> _gateways = gateways ?? DefaultGateways;
    private readonly object _gate = new();
    private readonly Dictionary<string, Track> _tracks = [];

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
        public readonly Queue<(DateTimeOffset At, string? Failure)> Window = new();
        public readonly Queue<ConnectPoint> Points = new();

        public int Failures => Window.Count(attempt => attempt.Failure is not null);
    }

    public static string AlertId(string targetId) => $"connect/{targetId}";

    public static string[] HistoryKeys(string targetId) =>
        [$"connect:{targetId}:ms", $"connect:{targetId}:fail", .. ConnectFailure.All.Select(failure => $"connect:{targetId}:{failure}")];

    public IReadOnlyList<ConnectState> States()
    {
        if (!options.Enabled)
            return [];
        lock (_gate)
        {
            return [.. targets.All.Select(target =>
            {
                _tracks.TryGetValue(target.Id, out var track);
                return new ConnectState(target.Id, target.Name, target.Address, track?.Last is { } last ? last.Failure is null : null,
                    track?.Last?.Ms, track?.Failures ?? 0, track?.Window.Count ?? 0, track?.Alert is not null, track?.LastFailure,
                    track?.LastFailureAt, track?.Checked, track is null ? [] : [.. track.Points]);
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
            for (var index = 0; index < current.Count; index++)
            {
                var target = current[index];
                if (!_tracks.TryGetValue(target.Id, out var track))
                {
                    // Spread over the interval instead of opening every connection at once. An alert from before a Hub restart goes on.
                    _tracks[target.Id] = track = new Track { Due = now + interval * index / current.Count, Alert = alerts?.Find(AlertId(target.Id)) };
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
        ActiveAlert? updated = null;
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
            track.Window.Enqueue((now, result.Failure));
            while (track.Window.Count > options.WindowAttempts)
                track.Window.Dequeue();

            if (result.Failure is null)
            {
                track.Successes++;
                if (track.Alert is { } ended && track.Successes >= options.ClearSuccesses)
                {
                    transition = new AlertTransition("recovered", ended, now);
                    track.Alert = null;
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
                    track.Alert = new ActiveAlert(AlertId(target.Id), target.Name, AlertCenter.ConnectType, target.Address,
                        track.Window.First(attempt => attempt.Failure is not null).At, Judge(target, track));
                    transition = new AlertTransition("raised", track.Alert, now);
                }
            }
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
    }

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
        var checks = (pings?.Invoke() ?? [])
            .Select(ping => (Address: IPAddress.TryParse(ping.Address, out var address) ? address : null, Recent: ping.Points.Where(point => point.T >= since).ToArray()))
            .Where(ping => ping.Address is not null && ping.Recent.Length > 0)
            .Select(ping => (Address: ping.Address!, Answers: ping.Recent.All(point => point.Loss < 100)))
            .ToArray();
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
