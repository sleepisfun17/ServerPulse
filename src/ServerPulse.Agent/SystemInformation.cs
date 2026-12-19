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

    public static SystemFacts Read()
    {
        var now = Environment.TickCount64;
        if (_addresses is null || now - _readAt > Refresh.TotalMilliseconds)
        {
            _addresses = ReadAddresses();
            _readAt = now;
        }

        var boot = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        return new SystemFacts(Version, _addresses.Length == 0 ? null : _addresses, boot, ReadBattery());
    }

    private static string ReadVersion()
    {
        var version = typeof(SystemInformation).Assembly.GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";
    }

    // Physical adapters that are up and have a routable IPv4 address; virtual switches and link-local addresses only add noise.
    private static string[] ReadAddresses()
    {
        try
        {
            List<string> result = [];
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                    || adapter.Description.Contains("virtual", StringComparison.OrdinalIgnoreCase)
                    || adapter.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address)
                        && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    {
                        result.Add(address.ToString());
                    }
                }
            }

            return [.. result.Distinct().Take(4)];
        }
        catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException)
        {
            return [];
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
