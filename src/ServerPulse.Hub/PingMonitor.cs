using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ServerPulse.Hub;

internal sealed class PingOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 30;
    /// <summary>When false (default) only private, Tailscale and link-local-free LAN addresses and a short list of public DNS resolvers can be pinged.</summary>
    public bool AllowAnyAddress { get; set; }

    public void Validate()
    {
        if (IntervalSeconds is < 10 or > 3600)
            throw new InvalidOperationException("Hub:Ping:IntervalSeconds must be between 10 and 3600.");
    }
}

internal sealed record PingTarget(string Id, string Name, string Address);

internal sealed record PingPoint(long T, double? Ms, double Loss);

internal sealed record PingState(string Id, string Name, string Address, bool? Up, double? LatencyMs, double? LossPercent,
    DateTimeOffset? CheckedUtc, DateTimeOffset? DownSinceUtc, PingPoint[] Points);

internal sealed record PingFile(int Version, PingTarget[] Targets);

/// <summary>What the Hub is allowed to ping: this network, Tailscale, and a few well-known public resolvers. Never arbitrary internet hosts.</summary>
internal static class PingPolicy
{
    private static readonly HashSet<string> PublicResolvers = new(StringComparer.Ordinal)
        { "1.1.1.1", "1.0.0.1", "8.8.8.8", "8.8.4.4", "9.9.9.9", "149.112.112.112" };

    public const int MaxTargets = 20;
    public const string NotAllowed = "Only addresses on your own network (10.x, 172.16-31.x, 192.168.x), Tailscale (100.64-127.x) and the public resolvers 1.1.1.1, 8.8.8.8 and 9.9.9.9 can be monitored.";

    public static bool IsValidName(string? name) =>
        name is { Length: >= 1 and <= 40 } && name.Trim() == name && name.All(character => !char.IsControl(character));

    public static bool IsValidAddress(string? address) =>
        address is { Length: >= 1 and <= 253 } && (IPAddress.TryParse(address, out _) || address.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_') && !address.StartsWith('.') && !address.EndsWith('.'));

    public static bool IsAllowed(IPAddress address, bool allowAny)
    {
        if (allowAny)
            return !IPAddress.IsLoopback(address) && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.None);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return PublicResolvers.Contains(address.ToString()) || IsLocal(address);
    }

    /// <summary>An address on this network or Tailscale, as opposed to the internet.</summary>
    public static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC;   // fc00::/7 unique local
        }
        return false;
    }
}

/// <summary>The list of targets, kept in <c>data/ping-targets.json</c>.</summary>
internal sealed class PingTargets
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly List<PingTarget> _targets = [];

    public PingTargets(string? path)
    {
        _path = path;
        if (path is not null && File.Exists(path))
        {
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.PingFile);
            _targets.AddRange(file?.Targets ?? []);
        }
    }

    public IReadOnlyList<PingTarget> All
    {
        get { lock (_gate) return _targets.ToArray(); }
    }

    public string? Add(string? name, string? address, out PingTarget? created)
    {
        created = null;
        if (!PingPolicy.IsValidName(name))
            return "Use a name of 1 to 40 characters.";
        if (!PingPolicy.IsValidAddress(address))
            return "Enter an IP address or a host name (letters, digits, dots and hyphens).";
        lock (_gate)
        {
            if (_targets.Count >= PingPolicy.MaxTargets)
                return $"At most {PingPolicy.MaxTargets} targets.";
            if (_targets.Any(target => target.Address.Equals(address, StringComparison.OrdinalIgnoreCase)))
                return "That address is already monitored.";
            created = new PingTarget(Guid.NewGuid().ToString("N")[..8], name!, address!);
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
        File.WriteAllText(temporary, JsonSerializer.Serialize(new PingFile(1, [.. _targets]), HubJson.Context.PingFile));
        File.Move(temporary, _path, overwrite: true);
    }
}

/// <summary>Pings every target in turn, remembers the last hour in memory, stores one-minute history and raises one alert per outage.</summary>
internal sealed class PingWorker(PingTargets targets, PingOptions options, TimeProvider clock, IAlertNotifier notifier,
    ILogger<PingWorker> logger, HistoryStore? history = null, AlertCenter? alerts = null) : BackgroundService
{
    internal int Rounds { get; init; } = 3;
    internal int TimeoutMilliseconds { get; init; } = 1000;
    private const int DownAfterFailedChecks = 3;
    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly object _gate = new();
    private readonly Dictionary<string, Track> _tracks = [];

    private sealed class Track
    {
        public bool? Up;
        public double? Latency;
        public double? Loss;
        public DateTimeOffset? Checked;
        public DateTimeOffset? DownSince;
        public int FailedChecks;
        public bool AlertRaised;
        public readonly Queue<PingPoint> Points = new();
    }

    public IReadOnlyList<PingState> States()
    {
        lock (_gate)
        {
            return [.. targets.All.Select(target =>
            {
                _tracks.TryGetValue(target.Id, out var track);
                return new PingState(target.Id, target.Name, target.Address, track?.Up, track?.Latency, track?.Loss, track?.Checked,
                    track?.DownSince, track is null ? [] : [.. track.Points]);
            })];
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.IntervalSeconds));
        try
        {
            do
                await CheckAllAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task CheckAllAsync(CancellationToken cancellationToken)
    {
        var current = targets.All;
        await Task.WhenAll(current.Select(target => CheckAsync(target, cancellationToken)));
        lock (_gate)
        {
            foreach (var stale in _tracks.Keys.Where(id => current.All(target => target.Id != id)).ToArray())
                _tracks.Remove(stale);
        }
    }

    private async Task CheckAsync(PingTarget target, CancellationToken cancellationToken)
    {
        var (latency, loss) = await MeasureAsync(target, cancellationToken);
        var now = clock.GetUtcNow();
        AlertTransition? transition = null;
        lock (_gate)
        {
            if (!_tracks.TryGetValue(target.Id, out var track))
            {
                _tracks[target.Id] = track = new Track();
                // An outage that began before the Hub restarted is not reported a second time.
                if (alerts?.Find(AlertId(target.Id)) is { } ongoing)
                    (track.AlertRaised, track.DownSince) = (true, ongoing.StartedAtUtc);
            }
            track.Latency = latency;
            track.Loss = loss;
            track.Checked = now;
            track.Up = loss < 100;
            track.Points.Enqueue(new PingPoint(now.ToUnixTimeSeconds(), latency, loss));
            while (track.Points.Count > 0 && now.ToUnixTimeSeconds() - track.Points.Peek().T > Retention.TotalSeconds)
                track.Points.Dequeue();
            if (loss >= 100)
            {
                track.FailedChecks++;
                track.DownSince ??= now;
                if (track.FailedChecks >= DownAfterFailedChecks && !track.AlertRaised)
                {
                    track.AlertRaised = true;
                    transition = new AlertTransition("raised", Alert(target, track.DownSince.Value), now);
                }
            }
            else
            {
                if (track.AlertRaised)
                    transition = new AlertTransition("recovered", Alert(target, track.DownSince ?? now), now);
                track.AlertRaised = false;
                track.FailedChecks = 0;
                track.DownSince = null;
            }
        }
        history?.RecordValues("ping", now, [($"ping:{target.Id}:ms", latency), ($"ping:{target.Id}:loss", loss)]);
        // The target can be removed while its answer is awaited.
        if (transition is not null && targets.All.Any(current => current.Id == target.Id))
            notifier.Enqueue(transition);
    }

    private static ActiveAlert Alert(PingTarget target, DateTimeOffset since) =>
        new(AlertId(target.Id), target.Name, AlertCenter.PingType, target.Address, since);

    public static string AlertId(string targetId) => $"ping/{targetId}";

    private async Task<(double? Latency, double Loss)> MeasureAsync(PingTarget target, CancellationToken cancellationToken)
    {
        IPAddress? address = null;
        try
        {
            address = IPAddress.TryParse(target.Address, out var literal)
                ? literal
                : (await Dns.GetHostAddressesAsync(target.Address, cancellationToken))
                    .Where(candidate => PingPolicy.IsAllowed(candidate, options.AllowAnyAddress)).FirstOrDefault();
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            logger.LogDebug("Could not resolve {Name}.", target.Name);
        }
        // A name that now points outside the allowed ranges is treated as down, so a changed DNS record cannot aim the Hub elsewhere.
        if (address is null || !PingPolicy.IsAllowed(address, options.AllowAnyAddress))
            return (null, 100);

        using var ping = new Ping();
        var times = new List<double>();
        for (var round = 0; round < Rounds; round++)
        {
            try
            {
                var reply = await ping.SendPingAsync(address, TimeoutMilliseconds);
                if (reply.Status == IPStatus.Success)
                    times.Add(reply.RoundtripTime);
            }
            catch (Exception exception) when (exception is PingException or InvalidOperationException or SocketException)
            {
            }
            if (round < Rounds - 1)
                await Task.Delay(200, cancellationToken);
        }
        return (times.Count == 0 ? null : times.Average(), (Rounds - times.Count) * 100.0 / Rounds);
    }
}
