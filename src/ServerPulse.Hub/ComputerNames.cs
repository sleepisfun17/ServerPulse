namespace ServerPulse.Hub;

/// <summary>
/// Windows reports at most 15 characters of a computer name (the NetBIOS limit) to programs such as the Agent,
/// so a 16-character name like MIRUKU-HP-SERVER arrives as MIRUKU-HP-SERVE. Roster and node-key names are
/// shortened the same way, so the full name can be typed in the settings.
/// </summary>
internal static class ComputerNames
{
    public const int MaxLength = 15;

    public static string Normalize(string name) => name.Length > MaxLength ? name[..MaxLength] : name;

    public static Dictionary<string, T> ToDictionary<T>(IEnumerable<IConfigurationSection> entries,
        Func<IConfigurationSection, T> value, string setting)
    {
        var result = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var name = Normalize(entry.Key);
            if (!result.TryAdd(name, value(entry)))
            {
                throw new InvalidOperationException(
                    $"{setting} lists '{entry.Key}' twice after Windows' 15-character computer name limit is applied ('{name}').");
            }
        }

        return result;
    }
}
