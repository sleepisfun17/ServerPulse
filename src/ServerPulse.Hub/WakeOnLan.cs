using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ServerPulse.Hub;

internal sealed class WolOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 30;
    public int FastIntervalSeconds { get; set; } = 3;
    public int FastWindowSeconds { get; set; } = 60;

    public void Validate()
    {
        if (IntervalSeconds is < 5 or > 3600)
            throw new InvalidOperationException("Hub:Wol:IntervalSeconds must be between 5 and 3600.");
        if (FastIntervalSeconds is < 1 or > 60)
            throw new InvalidOperationException("Hub:Wol:FastIntervalSeconds must be between 1 and 60.");
        if (FastWindowSeconds is < 10 or > 600)
            throw new InvalidOperationException("Hub:Wol:FastWindowSeconds must be between 10 and 600.");
    }
}

/// <summary>Wake-on-LAN settings saved on a monitored computer in <c>data/machines.json</c>.</summary>
internal sealed record WolConfig(string Mac, string? Broadcast = null, int Port = 9);

/// <summary>An agentless device (such as a household PC, NAS or Linux box) that can be woken from the Hub.</summary>
internal sealed record WolDevice(string Id, string Name, string Mac, string? Address = null, string? Broadcast = null, int Port = 9);

internal sealed record WolState(string Id, string Name, string Mac, string? Address, string? Broadcast, int Port,
    bool? Up, DateTimeOffset? CheckedUtc, DateTimeOffset? WokeUtc);

internal sealed record WolFile(int Version, WolDevice[] Devices);

internal sealed record WolDeviceRequest(string? Name, string? Mac, string? Address = null, string? Broadcast = null, int? Port = null);

internal sealed record MachineWolRequest(string? Mac, string? Broadcast = null, int? Port = null);

internal static class WolPolicy
{
    public const int MaxDevices = 40;
    public const int DefaultPort = 9;
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(3);

    /// <summary>Accepts colon, hyphen, dot or bare 12-hex MACs; rejects all-zero and broadcast MACs.</summary>
    public static string? NormalizeMac(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        Span<char> hex = stackalloc char[12];
        var count = 0;
        foreach (var ch in raw.Trim())
        {
            if (ch is ':' or '-' or '.')
                continue;
            if (!char.IsAsciiHexDigit(ch) || count >= 12)
                return null;
            hex[count++] = char.ToUpperInvariant(ch);
        }
        if (count != 12)
            return null;
        var canonical = $"{hex[0..2]}:{hex[2..4]}:{hex[4..6]}:{hex[6..8]}:{hex[8..10]}:{hex[10..12]}";
        return canonical is "00:00:00:00:00:00" or "FF:FF:FF:FF:FF:FF" ? null : canonical;
    }

    public static byte[] BuildMagicPacket(string normalizedMac)
    {
        var mac = Convert.FromHexString(normalizedMac.Replace(":", "", StringComparison.Ordinal));
        if (mac.Length != 6)
            throw new ArgumentException("Expected a 6-byte MAC address.", nameof(normalizedMac));
        var packet = new byte[6 + 16 * 6];
        packet.AsSpan(0, 6).Fill(0xFF);
        for (var i = 0; i < 16; i++)
            mac.CopyTo(packet, 6 + i * 6);
        return packet;
    }

    public static bool IsValidPort(int port) => port is >= 1 and <= 65535;

    public static bool IsValidBroadcast(string? broadcast, bool allowAny)
    {
        if (string.IsNullOrWhiteSpace(broadcast))
            return true;
        if (!IPAddress.TryParse(broadcast.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        if (ip.Equals(IPAddress.Broadcast))
            return true;
        if (allowAny)
            return !IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any);
        return PingPolicy.IsLocal(ip);
    }

    public static IPAddress[] SubnetBroadcastAddresses()
    {
        List<IPAddress> result = [];
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    || adapter.Description.Contains("virtual", StringComparison.OrdinalIgnoreCase)
                    || adapter.Description.Contains("tailscale", StringComparison.OrdinalIgnoreCase)
                    || adapter.Description.Contains("wireguard", StringComparison.OrdinalIgnoreCase)
                    || adapter.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address))
                        continue;
                    var ip = unicast.Address.GetAddressBytes();
                    if (ip[0] == 169 && ip[1] == 254)
                        continue;
                    var mask = unicast.IPv4Mask?.GetAddressBytes();
                    if (mask is not { Length: 4 } || mask.All(b => b == 0))
                        continue;
                    var bcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        bcast[i] = (byte)(ip[i] | ~mask[i]);
                    result.Add(new IPAddress(bcast));
                }
            }
        }
        catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException)
        {
        }

        if (result.Count == 0)
            result.Add(IPAddress.Broadcast);
        return [.. result.Distinct()];
    }
}

internal interface IWolSender
{
    Task SendAsync(string normalizedMac, string? broadcast, int port, CancellationToken cancellationToken);
}

internal sealed class UdpWolSender : IWolSender
{
    public async Task SendAsync(string normalizedMac, string? broadcast, int port, CancellationToken cancellationToken)
    {
        var packet = WolPolicy.BuildMagicPacket(normalizedMac);
        var targets = !string.IsNullOrWhiteSpace(broadcast)
            ? [IPAddress.Parse(broadcast.Trim())]
            : WolPolicy.SubnetBroadcastAddresses();

        using var client = new UdpClient(AddressFamily.InterNetwork);
        client.EnableBroadcast = true;
        for (var round = 0; round < 3; round++)
        {
            foreach (var address in targets)
                await client.SendAsync(packet, new IPEndPoint(address, port), cancellationToken);
            if (round < 2)
                await Task.Delay(100, cancellationToken);
        }
    }
}

/// <summary>Agentless Wake-on-LAN devices, stored in <c>data/wol.json</c>.</summary>
internal sealed class WolDevices
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly List<WolDevice> _devices = [];

    public WolDevices(string? path)
    {
        _path = path;
        if (path is not null && File.Exists(path))
        {
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.WolFile);
            _devices.AddRange(file?.Devices ?? []);
        }
    }

    public IReadOnlyList<WolDevice> All
    {
        get { lock (_gate) return _devices.ToArray(); }
    }

    public WolDevice? Find(string id)
    {
        lock (_gate) return _devices.FirstOrDefault(device => device.Id == id);
    }

    public string? Add(string? name, string? mac, string? address, string? broadcast, int port, bool allowAny, out WolDevice? created)
    {
        created = null;
        if (!PingPolicy.IsValidName(name))
            return "Use a name of 1 to 40 characters.";
        var normalized = WolPolicy.NormalizeMac(mac);
        if (normalized is null)
            return "Enter a MAC address such as AA:BB:CC:DD:EE:FF.";
        var cleanAddress = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
        if (cleanAddress is not null)
        {
            if (!PingPolicy.IsValidAddress(cleanAddress))
                return "Enter an IP address or a host name (letters, digits, dots and hyphens).";
            if (IPAddress.TryParse(cleanAddress, out var literal) && !PingPolicy.IsAllowed(literal, allowAny))
                return PingPolicy.NotAllowed;
        }
        var cleanBroadcast = string.IsNullOrWhiteSpace(broadcast) ? null : broadcast.Trim();
        if (!WolPolicy.IsValidBroadcast(cleanBroadcast, allowAny))
            return "Enter a valid LAN broadcast IPv4 address (for example 192.168.1.255) or leave it blank.";
        if (!WolPolicy.IsValidPort(port))
            return "Use a port between 1 and 65535.";

        lock (_gate)
        {
            if (_devices.Count >= WolPolicy.MaxDevices)
                return $"At most {WolPolicy.MaxDevices} Wake-on-LAN devices.";
            if (_devices.Any(device => device.Mac.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
                return "That MAC address is already on the list.";
            created = new WolDevice(Guid.NewGuid().ToString("N")[..8], name!, normalized, cleanAddress, cleanBroadcast, port);
            _devices.Add(created);
            Save();
        }
        return null;
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (_devices.RemoveAll(device => device.Id == id) == 0)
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
        File.WriteAllText(temporary, JsonSerializer.Serialize(new WolFile(1, [.. _devices]), HubJson.Context.WolFile));
        File.Move(temporary, _path, overwrite: true);
    }
}

/// <summary>
/// Tracks live On/Off status of agentless Wake-on-LAN devices (without raising downtime alerts)
/// and enforces per-target wake cooldowns. Speeds up polling briefly after a wake packet is sent.
/// </summary>
internal sealed class WolWorker(WolDevices devices, WolOptions options, PingOptions pingOptions, TimeProvider clock,
    ILogger<WolWorker> logger) : BackgroundService
{
    internal int TimeoutMilliseconds { get; init; } = 800;
    private readonly object _gate = new();
    private readonly Dictionary<string, Track> _tracks = [];
    private readonly Dictionary<string, DateTimeOffset> _lastWoke = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Track
    {
        public bool? Up;
        public DateTimeOffset? CheckedUtc;
        public DateTimeOffset? WokeUtc;
    }

    public IReadOnlyList<WolState> States()
    {
        lock (_gate)
        {
            return [.. devices.All.Select(device =>
            {
                _tracks.TryGetValue(device.Id, out var track);
                return new WolState(device.Id, device.Name, device.Mac, device.Address, device.Broadcast, device.Port,
                    track?.Up, track?.CheckedUtc, track?.WokeUtc);
            })];
        }
    }

    public bool TryBeginWake(string key, string? deviceId = null)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (_lastWoke.TryGetValue(key, out var previous) && now - previous < WolPolicy.Cooldown)
                return false;
            _lastWoke[key] = now;
            if (deviceId is not null)
            {
                if (!_tracks.TryGetValue(deviceId, out var track))
                    _tracks[deviceId] = track = new Track();
                track.WokeUtc = now;
            }
            return true;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.FastIntervalSeconds));
        try
        {
            do
                await CheckDueAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal async Task CheckDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var current = devices.All;
        List<WolDevice> due = [];
        lock (_gate)
        {
            foreach (var stale in _tracks.Keys.Where(id => current.All(device => device.Id != id)).ToArray())
                _tracks.Remove(stale);

            foreach (var device in current)
            {
                if (string.IsNullOrWhiteSpace(device.Address))
                    continue;
                _tracks.TryGetValue(device.Id, out var track);
                var fast = track?.WokeUtc is { } woke && now - woke <= TimeSpan.FromSeconds(options.FastWindowSeconds) && track.Up != true;
                var interval = TimeSpan.FromSeconds(fast ? options.FastIntervalSeconds : options.IntervalSeconds);
                if (track?.CheckedUtc is not { } checkedAt || now - checkedAt >= interval)
                    due.Add(device);
            }
        }

        await Task.WhenAll(due.Select(device => CheckAsync(device, cancellationToken)));
    }

    private async Task CheckAsync(WolDevice device, CancellationToken cancellationToken)
    {
        var up = await ProbeAsync(device, cancellationToken);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (!_tracks.TryGetValue(device.Id, out var track))
                _tracks[device.Id] = track = new Track();
            track.Up = up;
            track.CheckedUtc = now;
            if (up)
                track.WokeUtc = null;
        }
    }

    private async Task<bool> ProbeAsync(WolDevice device, CancellationToken cancellationToken)
    {
        IPAddress? address = null;
        try
        {
            address = IPAddress.TryParse(device.Address, out var literal)
                ? literal
                : (await Dns.GetHostAddressesAsync(device.Address!, cancellationToken))
                    .Where(candidate => PingPolicy.IsAllowed(candidate, pingOptions.AllowAnyAddress)).FirstOrDefault();
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            logger.LogDebug("Could not resolve Wake-on-LAN device {Name}.", device.Name);
        }
        if (address is null || !PingPolicy.IsAllowed(address, pingOptions.AllowAnyAddress))
            return false;

        using var ping = new Ping();
        try
        {
            var reply = await ping.SendPingAsync(address, TimeoutMilliseconds);
            return reply.Status == IPStatus.Success;
        }
        catch (Exception exception) when (exception is PingException or InvalidOperationException or SocketException)
        {
            return false;
        }
    }
}
