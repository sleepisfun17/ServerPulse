using System.Diagnostics;

namespace ServerPulse.Agent;

/// <summary>
/// Processor power from the "Energy Meter" counters of Windows, which need no driver. They exist on computers whose processor
/// reports its energy use; a virtual machine has none. The counter is a running total, so the result is the true average since the last reading.
/// </summary>
internal sealed class EnergyMeter : IDisposable
{
    private const double JoulesPerPicowattHour = 3.6e-9;
    private const double MaxWatts = 10_000;
    private static readonly long RetryMilliseconds = (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
    private readonly WildcardCounter _energy = new(@"\Energy Meter(*)\Energy");
    private SafePdhQueryHandle? _query;
    private long _retryAfter;
    private Dictionary<string, long> _previous = [];
    private long _previousTimestamp;

    /// <summary>Null when there is no meter, and at the first reading.</summary>
    public double? ReadWatts()
    {
        if (_query is null && !TryOpen())
            return null;
        if (PdhNative.CollectQueryData(_query!) != 0 || _energy.Read() is not { Failure: null } rows)
        {
            Close();
            return null;
        }

        var timestamp = Stopwatch.GetTimestamp();
        var current = Packages(rows.Values.Where(row => PdhNative.IsUsable(row.Value.Status)).Select(row => (row.Key, row.Value.FirstValue)));
        var watts = Watts(_previous, current, _previousTimestamp == 0 ? 0 : Stopwatch.GetElapsedTime(_previousTimestamp, timestamp).TotalSeconds);
        _previous = current;
        _previousTimestamp = timestamp;
        return watts;
    }

    /// <summary>The whole-processor meters, one per socket. The others (cores, built-in graphics, memory) are parts of them.</summary>
    internal static Dictionary<string, long> Packages(IEnumerable<(string Name, long Energy)> rows) =>
        rows.Where(row => row.Energy > 0 && row.Name.EndsWith("_PKG", StringComparison.OrdinalIgnoreCase)).ToDictionary(row => row.Name, row => row.Energy);

    internal static double? Watts(Dictionary<string, long> before, Dictionary<string, long> now, double seconds)
    {
        // A total that did not move, went back (the computer slept) or lost a socket says nothing about this moment.
        if (seconds <= 0 || now.Count == 0 || now.Count != before.Count || now.Any(row => !before.TryGetValue(row.Key, out var old) || row.Value <= old))
            return null;
        var watts = now.Sum(row => (double)(row.Value - before[row.Key])) * JoulesPerPicowattHour / seconds;
        return watts <= MaxWatts ? Math.Round(watts, 1) : null;
    }

    public void Dispose() => Close();

    private bool TryOpen()
    {
        if (Environment.TickCount64 < _retryAfter)
            return false;
        if (PdhNative.OpenQuery(null, 0, out var query) == 0 && !query.IsInvalid)
        {
            _query = query;
            if (_energy.TryBind(query))
                return true;
        }
        else
        {
            query.Dispose();
        }
        Close();
        return false;
    }

    private void Close()
    {
        _query?.Dispose();
        _query = null;
        _energy.Clear();
        _previous = [];
        _previousTimestamp = 0;
        _retryAfter = Environment.TickCount64 + RetryMilliseconds;
    }
}
