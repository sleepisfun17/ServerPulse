using System.Diagnostics;
using System.Runtime.InteropServices;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class NetworkSampler
{
    private const uint InterfaceUp = 1;
    private const uint LoopbackType = 24;
    private const byte FilterInterface = 0b00000010;
    private Dictionary<Guid, Baseline> baselines = [];

    public unsafe NetworkMetrics[]? Read(CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        var status = GetIfTable2(out var table);
        if (status != 0)
        {
            baselines.Clear();
            diagnostics.Report("network", null, DiagnosticReasons.FromWin32(unchecked((int)status)), sampledAt);
            return null;
        }

        try
        {
            var timestamp = Stopwatch.GetTimestamp();
            var rows = &table->FirstRow;
            List<NetworkMetrics> readings = [];
            Dictionary<Guid, Baseline> current = [];
            for (var index = 0; index < table->Count; index++)
            {
                var row = rows + index;
                if (row->OperStatus != InterfaceUp || row->Type == LoopbackType ||
                    (row->InterfaceFlags & FilterInterface) != 0 || row->InterfaceGuid == Guid.Empty)
                {
                    continue;
                }

                var id = row->InterfaceGuid;
                if (!current.TryAdd(id, new Baseline(row->OutOctets, row->InOctets, timestamp)))
                    continue;

                var name = new string(row->Alias);
                if (string.IsNullOrWhiteSpace(name))
                    name = new string(row->Description);
                var idText = id.ToString("D");
                if (string.IsNullOrWhiteSpace(name))
                    name = idText;
                double? upload = null;
                double? download = null;
                if (baselines.TryGetValue(id, out var previous) && timestamp > previous.Timestamp)
                {
                    var seconds = Stopwatch.GetElapsedTime(previous.Timestamp, timestamp).TotalSeconds;
                    upload = Rate(previous.Upload, row->OutOctets, seconds);
                    download = Rate(previous.Download, row->InOctets, seconds);
                }

                if (upload is null)
                    diagnostics.Report("network.uploadMbPerSecond", name, DiagnosticReasons.WarmingUp, sampledAt);
                if (download is null)
                    diagnostics.Report("network.downloadMbPerSecond", name, DiagnosticReasons.WarmingUp, sampledAt);
                readings.Add(new NetworkMetrics(idText, name, upload, download));
            }

            baselines = current;
            return readings.ToArray();
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    private static double? Rate(ulong previous, ulong reading, double seconds) =>
        reading >= previous ? (reading - previous) / seconds / 1_000_000 : null;

    private readonly record struct Baseline(ulong Upload, ulong Download, long Timestamp);

    // The Windows table has an inline variable-length array and may pad before its first row.
    [StructLayout(LayoutKind.Sequential)]
    private struct MibIfTable2
    {
        internal uint Count;
        internal MibIfRow2 FirstRow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MibIfRow2
    {
        internal ulong InterfaceLuid;
        internal uint InterfaceIndex;
        internal Guid InterfaceGuid;
        internal fixed char Alias[257];
        internal fixed char Description[257];
        internal uint PhysicalAddressLength;
        internal fixed byte PhysicalAddress[32];
        internal fixed byte PermanentPhysicalAddress[32];
        internal uint Mtu;
        internal uint Type;
        internal uint TunnelType;
        internal uint MediaType;
        internal uint PhysicalMediumType;
        internal uint AccessType;
        internal uint DirectionType;
        internal byte InterfaceFlags;
        internal uint OperStatus;
        internal uint AdminStatus;
        internal uint MediaConnectState;
        internal Guid NetworkGuid;
        internal uint ConnectionType;
        internal ulong TransmitLinkSpeed;
        internal ulong ReceiveLinkSpeed;
        internal ulong InOctets;
        internal ulong InUnicastPackets;
        internal ulong InNonUnicastPackets;
        internal ulong InDiscards;
        internal ulong InErrors;
        internal ulong InUnknownProtocols;
        internal ulong InUnicastOctets;
        internal ulong InMulticastOctets;
        internal ulong InBroadcastOctets;
        internal ulong OutOctets;
        internal ulong OutUnicastPackets;
        internal ulong OutNonUnicastPackets;
        internal ulong OutDiscards;
        internal ulong OutErrors;
        internal ulong OutUnicastOctets;
        internal ulong OutMulticastOctets;
        internal ulong OutBroadcastOctets;
        internal ulong OutQueueLength;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern unsafe uint GetIfTable2(out MibIfTable2* table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern unsafe void FreeMibTable(MibIfTable2* table);
}
