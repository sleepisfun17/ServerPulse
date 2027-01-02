namespace ServerPulse.Contracts;

public static class MetricValidation
{
    public static string? Validate(MetricSample sample)
    {
        if (sample.SchemaVersion is not (1 or 2 or 3 or 4 or 5 or 6))
        {
            return "Expected schemaVersion 1, 2, 3, 4, 5 or 6.";
        }

        if (sample.SchemaVersion < 3 && (sample.Gpus is not null || sample.PhysicalDisks is not null || sample.Extras is not null))
        {
            return "GPU, physical disk and extra metrics require schemaVersion 3.";
        }

        if (sample.SchemaVersion < 4 && (sample.System is not null
            || sample.PhysicalDisks?.Any(disk => disk.Interface is not null || disk.Firmware is not null || disk.StartStopCycles is not null) == true))
        {
            return "System facts require schemaVersion 4.";
        }

        if (sample.SchemaVersion < 5 && sample.Cpu?.PowerWatts is not null)
        {
            return "Processor power requires schemaVersion 5.";
        }

        if (sample.SchemaVersion < 6 && sample.System?.MacAddresses is not null)
        {
            return "Network adapter MAC addresses require schemaVersion 6.";
        }

        if (sample.SchemaVersion == 1 && (sample.Thermal is not null || sample.Diagnostics is not null ||
            sample.FullName is not null || sample.HyperV?.Vms?.Any(vm => vm?.VmId is not null) == true))
        {
            return "Thermal, diagnostics, VM identity and full computer name require schemaVersion 2.";
        }

        if (sample.FullName is not null && !HasText(sample.FullName, 255))
        {
            return "Invalid full computer name.";
        }

        if (!HasText(sample.Hostname, 255) || !HasText(sample.NodeRole, 128) || !HasText(sample.OsVersion, 256) ||
            sample.UptimeSeconds < 0)
        {
            return "Invalid node identity or uptime.";
        }

        if (sample.Cpu is null || sample.Memory is null || !IsPercent(sample.Cpu.UsagePercent) ||
            sample.Cpu.LogicalCoreCount is <= 0 || sample.Cpu.PowerWatts is not (null or >= 0 and <= 10000) || !IsPercent(sample.Memory.UsedPercent) ||
            !AreNonnegative(sample.Memory.UsedGb, sample.Memory.AvailableGb, sample.Memory.TotalGb))
        {
            return "Invalid CPU or memory metrics.";
        }

        if (sample.Disks is { } disks && !ValidRows(disks, disk => disk.Drive, IsDisk))
        {
            return "Invalid or duplicate drive metrics.";
        }

        if (sample.Network is { } adapters && !ValidRows(adapters, adapter => adapter.Id, IsNetworkAdapter))
        {
            return "Invalid or duplicate network adapter metrics.";
        }

        if (sample.Services is null || !ValidRows(sample.Services, service => service.Name, IsService))
        {
            return "Invalid or duplicate service metrics.";
        }

        if (sample.HyperV is { } hyperV &&
            (!IsModuleStatus(hyperV.Status, hyperV.SampledAtUtc) ||
            (hyperV.Vms is { } vms && !ValidVmInventory(vms))))
        {
            return "Invalid Hyper-V metrics.";
        }

        if (sample.Sql is { } sql && (!IsModuleStatus(sql.Status, sql.SampledAtUtc) ||
            !HasText(sql.InstanceName, 128) || sql.UserConnections is < 0 || sql.TotalServerMemoryKb is < 0 ||
            !IsPercent(sql.BufferCacheHitRatioPercent)))
        {
            return "Invalid SQL metrics.";
        }

        if (sample.FileServer is { } fileServer &&
            (!IsModuleStatus(fileServer.Status, fileServer.SampledAtUtc) || fileServer.SmbSessions is < 0))
        {
            return "Invalid file server metrics.";
        }

        if (sample.Thermal is { } thermal &&
            (!IsModuleStatus(thermal.Status, thermal.SampledAtUtc) ||
            (thermal.Zones is { } zones && (zones.Length > 64 || !ValidRows(zones, zone => zone.Name, IsThermalZone)))))
        {
            return "Invalid or duplicate thermal zone metrics.";
        }

        if (sample.Gpus is { } gpus && (gpus.Length > 8 || !ValidRows(gpus, gpu => gpu.Id, IsGpu)))
        {
            return "Invalid or duplicate GPU metrics.";
        }

        if (sample.PhysicalDisks is { } physical && (physical.Length > 64 || !ValidRows(physical, disk => disk.Id, IsPhysicalDisk)))
        {
            return "Invalid or duplicate physical disk metrics.";
        }

        if (sample.Extras is { } extras && (!IsPercent(extras.PageFileUsedPercent) || extras.ProcessorQueueLength is < 0 or > 100000 ||
            (extras.CpuModel is not null && !HasText(extras.CpuModel, 256))))
        {
            return "Invalid extra metrics.";
        }

        if (sample.System is { } facts && !IsSystemFacts(facts))
        {
            return "Invalid system facts.";
        }

        if (sample.Diagnostics is { } diagnostics && (diagnostics.Length > 64 || diagnostics.Any(item => !IsDiagnostic(item))))
        {
            return "Invalid collector diagnostics.";
        }

        return null;
    }

    private static bool IsDisk(DiskMetrics disk) =>
        disk.Drive is { Length: 2 } && char.IsAsciiLetter(disk.Drive[0]) && disk.Drive[1] == ':' &&
        IsPercent(disk.UsedPercent) &&
        AreNonnegative(disk.UsedGb, disk.FreeGb, disk.TotalGb, disk.ReadMbPerSecond, disk.WriteMbPerSecond);

    private static bool IsSystemFacts(SystemFacts facts) =>
        (facts.AgentVersion is null || (HasText(facts.AgentVersion, 32) && facts.AgentVersion.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '+')))
        && (facts.IpAddresses is null || (facts.IpAddresses.Length <= 8 && facts.IpAddresses.All(address => address is { Length: <= 45 } && System.Net.IPAddress.TryParse(address, out _))))
        && (facts.MacAddresses is null || (facts.MacAddresses.Length <= 8 && facts.MacAddresses.All(IsMacAddress)))
        && (facts.Sensors is null || (facts.Sensors.Length <= 16 && facts.Sensors.All(sensor => sensor is not null && HasText(sensor.Id, 64) && HasText(sensor.Name, 64) && HasText(sensor.Kind, 16) && IsTemperature(sensor.Celsius))))
        && (facts.Battery is null || (IsPercent(facts.Battery.Percent) && facts.Battery.MinutesRemaining is null or >= 0 and <= 100000));

    private static bool IsMacAddress(string? value)
    {
        if (value is not { Length: 17 })
            return false;
        for (var i = 0; i < 17; i++)
        {
            if (i % 3 == 2)
            {
                if (value[i] != ':')
                    return false;
            }
            else if (!char.IsAsciiHexDigit(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsGpu(GpuMetrics gpu) =>
        HasText(gpu.Id, 128) && HasText(gpu.Name, 256) && IsPercent(gpu.UsagePercent) && IsPercent(gpu.FanPercent) &&
        AreNonnegative(gpu.MemoryUsedGb, gpu.MemoryTotalGb, gpu.SharedMemoryUsedGb, gpu.PowerWatts, gpu.CoreClockMhz) &&
        IsTemperature(gpu.TemperatureCelsius) &&
        (gpu.Engines is null || (gpu.Engines.Length <= 16 && gpu.Engines.All(engine => engine is not null && HasText(engine.Type, 64) && IsPercent(engine.UsagePercent))));

    private static bool IsPhysicalDisk(PhysicalDiskMetrics disk) =>
        HasText(disk.Id, 128) && HasText(disk.Name, 256) && (disk.MediaType is null || HasText(disk.MediaType, 32)) &&
        (disk.Health is null || HasText(disk.Health, 32)) && IsTemperature(disk.TemperatureCelsius) && IsPercent(disk.WearPercent) &&
        disk.PowerOnHours is null or >= 0 && disk.ReadErrors is null or >= 0 && disk.WriteErrors is null or >= 0 && AreNonnegative(disk.SizeGb) &&
        (disk.Interface is null || HasText(disk.Interface, 16)) && (disk.Firmware is null || HasText(disk.Firmware, 32)) && disk.StartStopCycles is null or >= 0;

    private static bool IsTemperature(double? value) => value is null or > -100 and <= 300;

    private static bool IsNetworkAdapter(NetworkMetrics adapter) =>
        HasText(adapter.Id, 256) && HasText(adapter.Name, 256) &&
        AreNonnegative(adapter.UploadMbPerSecond, adapter.DownloadMbPerSecond);

    private static bool IsService(ServiceMetrics service) =>
        HasText(service.Name, 256) && service.Status is null or "Running" or "Stopped" or "Paused" or
            "StartPending" or "StopPending" or "ContinuePending" or "PausePending";

    private static bool IsVm(VmMetrics? vm) =>
        vm is not null && HasText(vm.Name, 256) && vm.State is "Running" or "Off" or "Paused" or "Saved" or "Other" &&
        AreNonnegative(vm.AssignedRamGb) && IsPercent(vm.CpuPercent) && (vm.VmId is null || HasText(vm.VmId, 128));

    private static bool ValidVmInventory(VmMetrics[] vms)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return vms.All(vm => IsVm(vm) && (vm.VmId is null || ids.Add(vm.VmId)));
    }

    private static bool IsThermalZone(ThermalZoneMetrics zone) =>
        HasText(zone.Name, 256) && zone.TemperatureCelsius is null or > -273.15 and <= 1000 &&
        IsPercent(zone.PassiveLimitPercent) && zone.ThrottleReason is null or "none" or "thermal" or "electrical";

    private static bool IsDiagnostic(MetricDiagnostic? item) =>
        item is not null && HasText(item.Metric, 128) && (item.Subject is null || HasText(item.Subject, 256)) &&
        item.Reason is "warmingUp" or "providerMissing" or "accessDenied" or "readFailed";

    private static bool IsModuleStatus(string status, DateTimeOffset? sampledAtUtc) =>
        status == "warmingUp" || (sampledAtUtc is not null && status is "ok" or "partial" or "unavailable");

    private static bool ValidRows<T>(T[] rows, Func<T, string> key, Func<T, bool> isValid) where T : class
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (row is null || !isValid(row) || !keys.Add(key(row)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasText(string? text, int maxLength) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= maxLength;

    private static bool IsPercent(double? value) => value is null or >= 0 and <= 100;

    private static bool AreNonnegative(params double?[] values) =>
        values.All(value => value is null or >= 0 and < double.PositiveInfinity);
}
