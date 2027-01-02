using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>Version, addresses and battery of this computer. The slow-changing parts are read at most once a minute.</summary>
internal static class SystemInformation
{
    private static readonly TimeSpan Refresh = TimeSpan.FromMinutes(1);
    private static readonly string Version = ReadVersion();
    private static long _readAt = long.MinValue;
    private static string[]? _addresses;
    private static string[]? _macs;

    public static SystemFacts Read()
    {
        var now = Environment.TickCount64;
        if (_addresses is null || _macs is null || now - _readAt > Refresh.TotalMilliseconds)
        {
            (_addresses, _macs) = ReadNetworkFacts();
            _readAt = now;
        }

        var boot = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        return new SystemFacts(Version, _addresses.Length == 0 ? null : _addresses, boot, ReadBattery(),
            MacAddresses: _macs.Length == 0 ? null : _macs);
    }

    private static string ReadVersion()
    {
        var version = typeof(SystemInformation).Assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    // Physical adapters that are up and have a routable IPv4 address; virtual switches and link-local addresses only add noise.
    // Wired Ethernet MACs come first so Wake-on-LAN auto-learning picks the LAN adapter over Wi-Fi when both are up.
    private static (string[] Addresses, string[] Macs) ReadNetworkFacts()
    {
        try
        {
            List<string> addresses = [];
            List<string> wiredMacs = [];
            List<string> otherMacs = [];
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    || adapter.Description.Contains("virtual", StringComparison.OrdinalIgnoreCase)
                    || adapter.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var hasRoutableIpv4 = false;
                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)
                        && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        addresses.Add(address.ToString());
                        hasRoutableIpv4 = true;
                    }
                }

                if (!hasRoutableIpv4)
                    continue;

                var bytes = adapter.GetPhysicalAddress().GetAddressBytes();
                if (bytes.Length == 6 && bytes.Any(b => b != 0) && bytes.Any(b => b != 0xFF))
                {
                    var mac = string.Join(':', bytes.Select(b => b.ToString("X2")));
                    if (adapter.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                        or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx)
                        wiredMacs.Add(mac);
                    else
                        otherMacs.Add(mac);
                }
            }

            return ([.. addresses.Distinct().Take(4)], [.. wiredMacs.Concat(otherMacs).Distinct().Take(4)]);
        }
        catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException)
        {
            return ([], []);
        }
    }

    private static BatteryMetrics? ReadBattery()
    {
        if (!GetSystemPowerStatus(out var status) || (status.BatteryFlag & 128) != 0 || status.BatteryFlag == 255)
            return null;
        double? percent = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null;
        int? minutes = status.BatteryLifeTime >= 0 ? (int)Math.Min(status.BatteryLifeTime / 60, 100000) : null;
        return new BatteryMetrics(percent, (status.BatteryFlag & 8) != 0, status.AcLineStatus == 1, minutes);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        internal byte AcLineStatus;
        internal byte BatteryFlag;
        internal byte BatteryLifePercent;
        internal byte SystemStatusFlag;
        internal int BatteryLifeTime;
        internal int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
