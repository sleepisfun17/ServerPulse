using System.Management;
using System.Runtime.InteropServices;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class HyperVWorker(
    AgentSettings settings,
    RoleSnapshots roles,
    ILogger<HyperVWorker> logger) : AgentWorker(logger)
{
    private static readonly TimeSpan WmiReadTimeout = TimeSpan.FromSeconds(5);
    private string? lastInventoryFailure;
    private bool assignedMemoryUnavailable;

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.RoleIntervalSeconds));
        do
        {
            var diagnostics = new CollectionDiagnostics();
            roles.Publish(Collect(diagnostics), diagnostics.ToArray());
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private HyperVMetrics Collect(CollectionDiagnostics diagnostics)
    {
        try
        {
            var scope = new ManagementScope(@"root\virtualization\v2");
            var vms = ReadInventory(scope);
            if (lastInventoryFailure is not null)
                Logger.LogInformation("Hyper-V inventory recovered.");
            lastInventoryFailure = null;

            string? memoryFailure = null;
            var assignedMemory = vms.Any(vm => vm.State is "Running" or "Paused") ? ReadMemory(scope, out memoryFailure) : [];
            var sampledAt = DateTimeOffset.UtcNow;
            var metrics = Array.ConvertAll(vms, vm => new VmMetrics(vm.Name, vm.State,
                vm.State is "Off" or "Saved" ? 0 : assignedMemory.TryGetValue(vm.Id, out var ram) ? ram : null,
                vm.State == "Running" ? vm.CpuPercent : null, vm.StableId));
            foreach (var vm in metrics)
            {
                if (vm.State is "Running" or "Paused" && vm.AssignedRamGb is null)
                    diagnostics.Report("hyperV.assignedRamGb", vm.Name, memoryFailure ?? DiagnosticReasons.ReadFailed, sampledAt);
                if (vm.State == "Running" && vm.CpuPercent is null)
                    diagnostics.Report("hyperV.cpuPercent", vm.Name, DiagnosticReasons.ReadFailed, sampledAt);
            }

            var partial = metrics.Any(vm => vm.State == "Other" ||
                (vm.State == "Running" && (vm.AssignedRamGb is null || vm.CpuPercent is null)) ||
                (vm.State == "Paused" && vm.AssignedRamGb is null));
            return new HyperVMetrics(sampledAt, partial ? "partial" : "ok", metrics);
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            if (lastInventoryFailure != exception.Message)
                Logger.LogWarning("Hyper-V inventory unavailable ({Reason}).", exception.Message);
            lastInventoryFailure = exception.Message;
            var sampledAt = DateTimeOffset.UtcNow;
            diagnostics.Report("hyperV.vms", null, DiagnosticReasons.FromException(exception), sampledAt);
            return new HyperVMetrics(sampledAt, "unavailable", null);
        }
    }

    private static VmInventory[] ReadInventory(ManagementScope scope)
    {
        using var searcher = new ManagementObjectSearcher(scope,
            new ObjectQuery("SELECT * FROM Msvm_VirtualSystemManagementService"), EnumerationSettings());
        using var results = searcher.Get();
        foreach (ManagementObject service in results)
        {
            using (service)
            using (var input = service.GetMethodParameters("GetSummaryInformation"))
            {
                // A null SettingData array requests the current summaries for all VMs.
                input["RequestedInformation"] = new uint[] { 0, 1, 100, 101 };
                using var output = service.InvokeMethod("GetSummaryInformation", input,
                    new InvokeMethodOptions { Timeout = WmiReadTimeout });
                if (output?["ReturnValue"] is not uint status || status != 0)
                    throw new InvalidOperationException($"GetSummaryInformation returned {output?["ReturnValue"] ?? "no status"}.");

                if (output["SummaryInformation"] is not ManagementBaseObject[] summaries)
                    return [];

                try
                {
                    var vms = new List<VmInventory>(summaries.Length);
                    foreach (var vm in summaries)
                    {
                        if (vm["Name"] is not string id || string.IsNullOrWhiteSpace(id))
                            continue;
                        var stableId = Guid.TryParse(id, out var vmId) ? vmId.ToString("D") : null;
                        var label = vm["ElementName"] as string;
                        var name = string.IsNullOrWhiteSpace(label) || label.Length > 256 ? id : label;
                        var state = vm["EnabledState"] switch
                        {
                            (ushort)2 => "Running",
                            (ushort)3 => "Off",
                            (ushort)32768 => "Paused",
                            (ushort)32769 => "Saved",
                            _ => "Other"
                        };
                        double? cpu = vm["ProcessorLoad"] is ushort load && load <= 100 ? load : null;
                        vms.Add(new VmInventory(stableId ?? id, stableId, name, state, cpu));
                    }

                    return vms.OrderBy(vm => vm.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                }
                finally
                {
                    foreach (var vm in summaries)
                        vm.Dispose();
                }
            }
        }

        throw new InvalidOperationException("The Hyper-V virtual system management service could not be found.");
    }

    private Dictionary<string, double> ReadMemory(ManagementScope scope, out string? failure)
    {
        failure = null;
        try
        {
            using var searcher = new ManagementObjectSearcher(scope,
                new ObjectQuery("SELECT SystemName, BlockSize, NumberOfBlocks FROM Msvm_Memory"), EnumerationSettings());
            using var results = searcher.Get();
            var assigned = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (ManagementObject memory in results)
            {
                using (memory)
                {
                    if (memory["SystemName"] is string id && memory["BlockSize"] is ulong size &&
                        memory["NumberOfBlocks"] is ulong count)
                    {
                        var key = Guid.TryParse(id, out var vmId) ? vmId.ToString("D") : id;
                        assigned[key] = assigned.GetValueOrDefault(key) + size * (double)count / 1_000_000_000;
                    }
                }
            }

            if (assignedMemoryUnavailable)
                Logger.LogInformation("Hyper-V assigned memory recovered.");
            assignedMemoryUnavailable = false;
            return assigned;
        }
        catch (Exception exception) when (IsProviderFailure(exception))
        {
            if (!assignedMemoryUnavailable)
                Logger.LogWarning("Hyper-V assigned memory unavailable ({Reason}).", exception.Message);
            assignedMemoryUnavailable = true;
            failure = DiagnosticReasons.FromException(exception);
            return [];
        }
    }

    private static System.Management.EnumerationOptions EnumerationSettings() => new()
    {
        ReturnImmediately = true,
        Rewindable = false,
        Timeout = WmiReadTimeout
    };

    private static bool IsProviderFailure(Exception exception) =>
        exception is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException or TimeoutException;

    private sealed record VmInventory(string Id, string? StableId, string Name, string State, double? CpuPercent);
}
