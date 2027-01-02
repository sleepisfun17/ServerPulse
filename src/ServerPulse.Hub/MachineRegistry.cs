using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerPulse.Hub;

/// <summary>
/// The computers the Hub accepts, kept in <c>data/machines.json</c> so an administrator can approve, rename and remove them
/// from the dashboard. <c>Hub:Nodes</c> from appsettings.json is merged in at every start, except machines that were
/// removed on purpose.
/// </summary>
internal sealed class MachineRegistry
{
    public const int MaxPending = 50;
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, MachineEntry> _machines = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PendingEntry> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);

    public MachineRegistry(string? path, IReadOnlyDictionary<string, string> configured, TimeProvider clock)
    {
        _path = path;
        _clock = clock;
        if (path is not null && File.Exists(path))
        {
            var file = JsonSerializer.Deserialize(File.ReadAllText(path), HubJson.Context.MachinesFile)
                ?? throw new InvalidDataException("data/machines.json is empty.");
            foreach (var machine in file.Machines ?? [])
                _machines[ComputerNames.Normalize(machine.Name)] = machine with { Name = ComputerNames.Normalize(machine.Name) };
            foreach (var pending in file.Pending ?? [])
                _pending[ComputerNames.Normalize(pending.Name)] = pending with { Name = ComputerNames.Normalize(pending.Name) };
            foreach (var name in file.Removed ?? [])
                _removed.Add(ComputerNames.Normalize(name));
        }

        foreach (var (name, role) in configured)
        {
            if (!_machines.ContainsKey(name) && !_removed.Contains(name))
                _machines[name] = new MachineEntry(name, role, null);
            _pending.Remove(name);
        }
    }

    public IReadOnlyList<MachineEntry> Machines
    {
        get
        {
            lock (_gate)
                return _machines.Values
                    .OrderBy(machine => machine.SortOrder ?? int.MaxValue)
                    .ThenBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
        }
    }

    public IReadOnlyList<PendingEntry> Pending
    {
        get { lock (_gate) return _pending.Values.OrderBy(pending => pending.FirstSeenUtc).ToArray(); }
    }

    public bool IsApproved(string name)
    {
        lock (_gate) return _machines.ContainsKey(ComputerNames.Normalize(name));
    }

    public MachineEntry? Find(string name)
    {
        lock (_gate) return _machines.TryGetValue(ComputerNames.Normalize(name), out var machine) ? machine : null;
    }

    /// <summary>Remembers an unknown computer that presented a valid key. False when it is already known or the list is full.</summary>
    public bool RecordPending(string name, string? fullName)
    {
        if (!IsValidComputerName(name))
            return false;
        name = ComputerNames.Normalize(name);
        fullName = fullName is not null && IsValidComputerName(fullName) ? fullName : null;
        lock (_gate)
        {
            if (_machines.ContainsKey(name))
                return false;
            var now = _clock.GetUtcNow();
            if (_pending.TryGetValue(name, out var existing))
            {
                var changed = fullName is not null && fullName != existing.FullName;
                _pending[name] = existing with { LastSeenUtc = now, FullName = fullName ?? existing.FullName };
                // Agents retry every few seconds; only a changed full name is worth a disk write.
                if (changed)
                    Save();
                return true;
            }
            if (_pending.Count >= MaxPending)
                return false;
            _pending[name] = new PendingEntry(name, fullName, now, now);
            Save();
            return true;
        }
    }

    public MachineEntry? Approve(string name, string? displayName)
    {
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_pending.Remove(name, out var pending))
                return null;
            _removed.Remove(name);
            var machine = new MachineEntry(name, "General", Clean(displayName));
            _machines[name] = machine;
            Save();
            return machine;
        }
    }

    public bool Reject(string name)
    {
        lock (_gate)
        {
            var removed = _pending.Remove(ComputerNames.Normalize(name));
            if (removed)
                Save();
            return removed;
        }
    }

    public bool Remove(string name)
    {
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_machines.Remove(name))
                return false;
            _removed.Add(name);
            Save();
            return true;
        }
    }

    public bool Rename(string name, string? displayName) => Update(name, displayName, null, updateGroup: false);

    public bool Update(string name, string? displayName, string? group, bool updateGroup = true)
    {
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_machines.TryGetValue(name, out var machine))
                return false;
            _machines[name] = machine with
            {
                DisplayName = Clean(displayName),
                Group = updateGroup ? Clean(group) : machine.Group
            };
            Save();
            return true;
        }
    }

    public IReadOnlyDictionary<string, int> Reorder(IReadOnlyList<string> orderedNames)
    {
        lock (_gate)
        {
            var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var raw in orderedNames)
            {
                var key = ComputerNames.Normalize(raw);
                if (_machines.TryGetValue(key, out var machine) && !result.ContainsKey(key))
                {
                    _machines[key] = machine with { SortOrder = index };
                    result[key] = index;
                    index++;
                }
            }
            foreach (var machine in _machines.Values
                .Where(m => !result.ContainsKey(m.Name))
                .OrderBy(m => m.SortOrder ?? int.MaxValue)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray())
            {
                _machines[machine.Name] = machine with { SortOrder = index };
                result[machine.Name] = index;
                index++;
            }
            Save();
            return result;
        }
    }

    public bool SetAlerts(string name, AlertThresholds? thresholds)
    {
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_machines.TryGetValue(name, out var machine))
                return false;
            _machines[name] = machine with { Alerts = thresholds };
            Save();
            return true;
        }
    }

    public bool SetWol(string name, WolConfig? wol)
    {
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_machines.TryGetValue(name, out var machine))
                return false;
            _machines[name] = machine with { Wol = wol };
            Save();
            return true;
        }
    }

    /// <summary>Saves an Agent-reported MAC when no Wake-on-LAN MAC is configured yet; never overwrites a manual setting.</summary>
    public bool LearnMac(string name, string? mac)
    {
        var normalized = WolPolicy.NormalizeMac(mac);
        if (normalized is null)
            return false;
        name = ComputerNames.Normalize(name);
        lock (_gate)
        {
            if (!_machines.TryGetValue(name, out var machine) || machine.Wol is not null)
                return false;
            _machines[name] = machine with { Wol = new WolConfig(normalized) };
            Save();
            return true;
        }
    }

    /// <summary>Computer names are letters, digits, hyphens, underscores and dots; anything else never reaches the pending list.</summary>
    public static bool IsValidComputerName(string name) =>
        name.Length is >= 1 and <= 255 && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    public static string? Clean(string? displayName)
    {
        var text = displayName?.Trim();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    public static bool IsValidDisplayName(string? displayName) =>
        displayName is null || displayName.Trim().Length <= 64 && displayName.All(character => !char.IsControl(character));

    public static bool IsValidGroup(string? group) =>
        group is null || group.Trim().Length <= 40 && group.All(character => !char.IsControl(character));

    private void Save()
    {
        if (_path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var file = new MachinesFile(1, [.. _machines.Values], [.. _pending.Values], [.. _removed]);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(file, HubJson.Context.MachinesFile));
        File.Move(temporary, _path, overwrite: true);
    }
}

internal sealed record MachineEntry(string Name, string Role, string? DisplayName, AlertThresholds? Alerts = null,
    string? Group = null, int? SortOrder = null, WolConfig? Wol = null);

internal sealed record PendingEntry(string Name, string? FullName, DateTimeOffset FirstSeenUtc, DateTimeOffset LastSeenUtc);

internal sealed record MachinesFile(int Version, MachineEntry[]? Machines, PendingEntry[]? Pending, string[]? Removed);