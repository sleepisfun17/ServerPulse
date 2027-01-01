using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class WindowsMetrics : IDisposable
{
    private const double BytesPerGb = 1_000_000_000;
    private readonly AgentSettings settings;
    private readonly string hostname = Environment.MachineName;
    private readonly string? fullName = ComputerIdentity.FullName();
    private readonly string osVersion = RuntimeInformation.OSDescription;
    private readonly PdhQuery fastCounters;
    private readonly Dictionary<string, DriveCounters> driveCounters = new(StringComparer.OrdinalIgnoreCase);
    private readonly NetworkSampler network = new();
    private readonly string[] services;
    private readonly int? windowsLogicalCores;
    private readonly PdhCounter? cpuCounter;
    private readonly PdhCounter? pageFileCounter;
    private readonly PdhCounter? queueCounter;
    private readonly string? cpuModel = ReadCpuModel();
    private readonly PdhCounter? hypervisorCoreCounter;
    private readonly EnergyMeter energy = new();
    private CpuTimes? cpuBaseline;

    public WindowsMetrics(AgentSettings settings, ILogger<WindowsMetrics> logger)
    {
        this.settings = settings;
        services = settings.Services.Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var cores = WindowsNative.GetActiveProcessorCount(ushort.MaxValue);
        windowsLogicalCores = cores > 0 && cores <= int.MaxValue ? (int)cores : null;
        fastCounters = new PdhQuery(logger);
        pageFileCounter = fastCounters.Add(@"\Paging File(_Total)\% Usage", CounterKind.Percent);
        queueCounter = fastCounters.Add(@"\System\Processor Queue Length", CounterKind.Integer);
        if (settings.EnableHyperV)
        {
            cpuCounter = fastCounters.Add(@"\Hyper-V Hypervisor Logical Processor(_Total)\% Total Run Time", CounterKind.PercentRate);
            hypervisorCoreCounter = fastCounters.Add(@"\Hyper-V Hypervisor\Logical Processors", CounterKind.Integer);
        }
        else if (WindowsNative.GetActiveProcessorGroupCount() > 1 || windowsLogicalCores is > 64)
        {
            cpuCounter = fastCounters.Add(@"\Processor Information(_Total)\% Processor Time", CounterKind.PercentRate);
        }
    }

    public MetricSample Collect(RoleSnapshots roles, ExtraSnapshots extraSnapshots)
    {
        var sampledAt = DateTimeOffset.UtcNow;
        var diagnostics = new CollectionDiagnostics();
        var drives = EnumerateDrives(diagnostics, sampledAt);
        fastCounters.Collect();
        var roleSamples = roles.Read(diagnostics);
        var (gpus, physicalDisks) = extraSnapshots.Read(diagnostics);

        return new MetricSample(MetricJson.SchemaVersion, hostname, settings.NodeRole, sampledAt, osVersion,
            Environment.TickCount64 / 1000, ReadCpu(diagnostics, sampledAt) with { PowerWatts = energy.ReadWatts() }, ReadMemory(diagnostics, sampledAt),
            ReadDriveMetrics(drives, diagnostics, sampledAt), network.Read(diagnostics, sampledAt),
            Array.ConvertAll(services, name => ReadService(name, diagnostics, sampledAt)), roleSamples.HyperV,
            roleSamples.Sql, roleSamples.FileServer, roleSamples.Thermal, diagnostics.ToArray(), fullName,
            gpus, physicalDisks, new SystemExtras(pageFileCounter?.Value, queueCounter?.Integer is { } queue ? (int)Math.Min(queue, 100000) : null, cpuModel),
            SystemInformation.Read() with { Sensors = extraSnapshots.Sensors });
    }

    public void Dispose()
    {
        fastCounters.Dispose();
        energy.Dispose();
    }

    private static string? ReadCpuModel()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            var name = (key?.GetValue("ProcessorNameString") as string)?.Trim();
            return string.IsNullOrEmpty(name) || name.Length > 256 ? null : name;
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private CpuMetrics ReadCpu(CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        if (cpuCounter?.MissingReason is { } reason)
            diagnostics.Report("cpu.usagePercent", null, reason, sampledAt);

        if (hypervisorCoreCounter is not null)
        {
            var logicalCores = hypervisorCoreCounter.Integer is > 0 and <= int.MaxValue
                ? (int?)hypervisorCoreCounter.Integer : null;
            if (logicalCores is null)
                diagnostics.Report("cpu.logicalCoreCount", null, hypervisorCoreCounter.MissingReason ?? DiagnosticReasons.ReadFailed, sampledAt);
            return new CpuMetrics(cpuCounter?.Value, logicalCores);
        }

        if (windowsLogicalCores is null)
            diagnostics.Report("cpu.logicalCoreCount", null, DiagnosticReasons.ReadFailed, sampledAt);
        if (cpuCounter is not null)
            return new CpuMetrics(cpuCounter.Value, windowsLogicalCores);

        if (!WindowsNative.GetSystemTimes(out var idle, out var kernel, out var user))
        {
            cpuBaseline = null;
            diagnostics.Report("cpu.usagePercent", null, DiagnosticReasons.FromWin32(Marshal.GetLastPInvokeError()), sampledAt);
            return new CpuMetrics(null, windowsLogicalCores);
        }

        var baseline = cpuBaseline;
        cpuBaseline = new CpuTimes(idle, kernel, user);
        if (baseline is not { } before || idle < before.Idle || kernel < before.Kernel || user < before.User)
        {
            diagnostics.Report("cpu.usagePercent", null, DiagnosticReasons.WarmingUp, sampledAt);
            return new CpuMetrics(null, windowsLogicalCores);
        }

        var totalTicks = (double)(kernel - before.Kernel) + (user - before.User);
        var busyTicks = totalTicks - (idle - before.Idle);
        if (totalTicks <= 0 || busyTicks < 0)
        {
            diagnostics.Report("cpu.usagePercent", null, DiagnosticReasons.ReadFailed, sampledAt);
            return new CpuMetrics(null, windowsLogicalCores);
        }

        return new CpuMetrics(100 * busyTicks / totalTicks, windowsLogicalCores);
    }

    private static MemoryMetrics ReadMemory(CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        var status = new WindowsNative.MemoryStatus { Length = (uint)Marshal.SizeOf<WindowsNative.MemoryStatus>() };
        var read = WindowsNative.GlobalMemoryStatusEx(ref status);
        if (!read || status.AvailablePhysical > status.TotalPhysical ||
            status.TotalPhysical == 0)
        {
            var reason = read ? DiagnosticReasons.ReadFailed : DiagnosticReasons.FromWin32(Marshal.GetLastPInvokeError());
            diagnostics.Report("memory.usedPercent", null, reason, sampledAt);
            return new MemoryMetrics(null, null, null, null);
        }

        var used = status.TotalPhysical - status.AvailablePhysical;
        return new MemoryMetrics(used / BytesPerGb, status.AvailablePhysical / BytesPerGb,
            status.TotalPhysical / BytesPerGb, 100.0 * used / status.TotalPhysical);
    }

    private DriveInfo[]? EnumerateDrives(CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        DriveInfo[]? drives;
        try
        {
            drives = DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            drives = null;
            diagnostics.Report("disk", null, DiagnosticReasons.FromException(exception), sampledAt);
        }

        var driveNames = (drives ?? []).Select(drive => drive.Name.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var missing in driveCounters.Keys.Where(drive => !driveNames.Contains(drive)).ToArray())
        {
            var counters = driveCounters[missing];
            fastCounters.Remove(counters.Read);
            fastCounters.Remove(counters.Write);
            driveCounters.Remove(missing);
        }

        foreach (var name in driveNames)
        {
            if (!driveCounters.ContainsKey(name))
            {
                driveCounters[name] = new DriveCounters(
                    fastCounters.Add($@"\LogicalDisk({name})\Disk Read Bytes/sec", CounterKind.ByteRate),
                    fastCounters.Add($@"\LogicalDisk({name})\Disk Write Bytes/sec", CounterKind.ByteRate));
            }
        }

        return drives;
    }

    private DiskMetrics[]? ReadDriveMetrics(DriveInfo[]? drives, CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        return drives is null ? null : Array.ConvertAll(drives, drive =>
        {
            var name = drive.Name.TrimEnd('\\');
            var counters = driveCounters[name];
            if (counters.Read.MissingReason is { } readReason)
                diagnostics.Report("disk.readMbPerSecond", name, readReason, sampledAt);
            if (counters.Write.MissingReason is { } writeReason)
                diagnostics.Report("disk.writeMbPerSecond", name, writeReason, sampledAt);

            if (!WindowsNative.TryGetVolumeCapacity(drive.Name, out var total, out var free, out var capacityError))
            {
                diagnostics.Report("disk.usedPercent", name, DiagnosticReasons.FromWin32(capacityError), sampledAt);
                return new DiskMetrics(name, null, null, null, null, counters.Read.Value, counters.Write.Value);
            }

            var used = total - free;
            return new DiskMetrics(name, used / BytesPerGb, free / BytesPerGb, total / BytesPerGb,
                100.0 * used / total, counters.Read.Value, counters.Write.Value);
        });
    }

    private static ServiceMetrics ReadService(string name, CollectionDiagnostics diagnostics, DateTimeOffset sampledAt)
    {
        try
        {
            using var service = new ServiceController(name);
            return new ServiceMetrics(name, service.Status.ToString());
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or ArgumentException)
        {
            diagnostics.Report("services.status", name, DiagnosticReasons.FromException(exception), sampledAt);
            return new ServiceMetrics(name, null);
        }
    }

    private sealed record DriveCounters(PdhCounter Read, PdhCounter Write);
    private readonly record struct CpuTimes(ulong Idle, ulong Kernel, ulong User);
}

internal static class WindowsNative
{
    private static readonly bool SupportsVolumeSpace = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);

    internal static bool TryGetVolumeCapacity(string root, out double total, out double free, out int error)
    {
        if (SupportsVolumeSpace && GetDiskSpaceInformation(root, out var volume) == 0)
        {
            error = 0;
            var bytesPerUnit = (double)volume.BytesPerSector * volume.SectorsPerAllocationUnit;
            total = volume.ActualTotalAllocationUnits * bytesPerUnit;
            free = volume.ActualAvailableAllocationUnits * bytesPerUnit;
            return total > 0 && free <= total;
        }

        var available = GetDiskFreeSpaceEx(root, out var callerFree, out var totalBytes, out var freeBytes);
        error = available ? 0 : Marshal.GetLastPInvokeError();
        total = totalBytes;
        free = freeBytes;
        // The compatibility API can return a quota-limited total for the caller.
        return available && callerFree == freeBytes && totalBytes > 0 && freeBytes <= totalBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryStatus
    {
        internal uint Length;
        internal uint LoadPercent;
        internal ulong TotalPhysical;
        internal ulong AvailablePhysical;
        internal ulong TotalPageFile;
        internal ulong AvailablePageFile;
        internal ulong TotalVirtual;
        internal ulong AvailableVirtual;
        internal ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumeSpace
    {
        internal ulong ActualTotalAllocationUnits;
        internal ulong ActualAvailableAllocationUnits;
        private ulong actualPoolUnavailableAllocationUnits;
        private ulong callerTotalAllocationUnits;
        private ulong callerAvailableAllocationUnits;
        private ulong callerPoolUnavailableAllocationUnits;
        private ulong usedAllocationUnits;
        private ulong totalReservedAllocationUnits;
        private ulong volumeStorageReserveAllocationUnits;
        private ulong availableCommittedAllocationUnits;
        private ulong poolAvailableAllocationUnits;
        internal uint SectorsPerAllocationUnit;
        internal uint BytesPerSector;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern uint GetActiveProcessorCount(ushort groupNumber);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    internal static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll", EntryPoint = "GetDiskSpaceInformationW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetDiskSpaceInformation(string root, out VolumeSpace volume);

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
