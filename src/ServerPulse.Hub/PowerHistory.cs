using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

/// <summary>The measured power of a computer at one moment.</summary>
internal sealed partial record ChartPower(double? CpuWatts, double? GpuWatts)
{
    private const double MaxWatts = 10_000;

    public double Total => (CpuWatts ?? 0) + (GpuWatts ?? 0);

    /// <summary>Null when the computer reports no power at all.</summary>
    public static ChartPower? From(MetricSample sample)
    {
        var cpu = sample.Cpu.PowerWatts;
        // Graphics inside the processor are part of its meter already.
        var cards = (sample.Gpus ?? []).Where(gpu => gpu.PowerWatts is >= 0 and <= MaxWatts && (cpu is null || !IsBuiltIn(gpu.Name))).ToArray();
        double? gpu = cards.Length == 0 ? null : Math.Round(cards.Sum(card => card.PowerWatts!.Value), 1);
        return cpu is null && gpu is null ? null : new ChartPower(cpu, gpu);
    }

    internal static bool IsBuiltIn(string name)
    {
        var plain = TrademarkPattern().Replace(name, "").Trim();
        return plain.Contains("Intel", StringComparison.OrdinalIgnoreCase)
            ? !IntelCardPattern().IsMatch(plain)
            : BuiltInRadeonPattern().IsMatch(plain);
    }

    [GeneratedRegex(@"\((TM|R)\)", RegexOptions.IgnoreCase)]
    private static partial Regex TrademarkPattern();

    [GeneratedRegex(@"\bArc\s+(Pro\s+)?[A-Z]\d{2,3}|\bMax\b|\bFlex\b", RegexOptions.IgnoreCase)]
    private static partial Regex IntelCardPattern();

    // "AMD Radeon Graphics", "Radeon 780M Graphics" and "Radeon RX Vega 11 Graphics", but not "Radeon RX 7600M XT".
    [GeneratedRegex(@"\bRadeon\s+((RX\s+)?Vega\s+\d+\s+(Mobile\s+)?)?Graphics$|\bRadeon\s+\d{3}M(\s+Graphics)?$", RegexOptions.IgnoreCase)]
    private static partial Regex BuiltInRadeonPattern();
}

internal sealed record PowerAmount(double Kwh, double? Cost);

/// <param name="From">The day, or the first day of the month.</param>
internal sealed record PowerBar(DateOnly From, double CpuKwh, double GpuKwh, double RestKwh, double? Cost);

/// <param name="NowWatts">Null while the computer is offline. Includes <paramref name="RestWatts"/>.</param>
internal sealed record PowerComputer(string Hostname, double? NowWatts, double RestWatts, double? AverageWatts, bool HasCpu, bool HasGpu, PowerAmount Today, PowerAmount Total);

/// <param name="Since">The first recorded day.</param>
/// <param name="NotMeasured">Known computers that report no power and have no estimate.</param>
internal sealed record PowerReport(string Period, string Currency, DateOnly? Since, double? NowWatts, PowerAmount Today, PowerAmount Total,
    PowerBar[] Bars, PowerComputer[] Computers, string[] NotMeasured);

/// <summary>Energy per computer and day, in the same database file as the chart history. Costs and the estimated rest are added when it is read.</summary>
internal sealed class PowerHistory : IMetricHistory
{
    /// <summary>Time without a report for longer than this is not counted: nobody knows what the computer used.</summary>
    internal static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(30);
    private readonly object _pendingGate = new();
    // Held while rows move from memory to the database, so a reader never misses or doubles them.
    private readonly object _databaseGate = new();
    private readonly Dictionary<(string Host, int Day), Energy> _pending = [];
    private readonly Dictionary<string, DateTimeOffset> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _connectionString;
    private readonly string _path;
    private readonly int _keepDays;
    private readonly PowerSettings _settings;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public PowerHistory(string path, int keepDays, PowerSettings settings, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _keepDays = keepDays;
        _settings = settings;
        _clock = clock;
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS energy (
                    host TEXT NOT NULL COLLATE NOCASE,
                    day INTEGER NOT NULL,
                    cpu REAL NOT NULL,
                    gpu REAL NOT NULL,
                    seconds REAL NOT NULL,
                    PRIMARY KEY (host, day)) WITHOUT ROWID;
                """;
            command.ExecuteNonQuery();
            Available = true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            _logger.LogWarning(exception, "The power history in {Path} could not be opened.", path);
        }
    }

    public bool Available { get; }

    public void Record(string hostname, DateTimeOffset receivedAt, MetricSample sample)
    {
        if (!Available)
            return;
        var day = DayOf(receivedAt);
        lock (_pendingGate)
        {
            var known = _last.TryGetValue(hostname, out var last);
            _last[hostname] = receivedAt;
            var elapsed = receivedAt - last;
            if (!known || elapsed <= TimeSpan.Zero || elapsed > MaxGap)
                return;
            var hours = elapsed.TotalHours;
            var power = ChartPower.From(sample);
            _pending[(hostname, day)] = _pending.GetValueOrDefault((hostname, day))
                .Add(new Energy((power?.CpuWatts ?? 0) * hours, (power?.GpuWatts ?? 0) * hours, elapsed.TotalSeconds));
        }
    }

    public void Flush()
    {
        if (!Available)
            return;
        lock (_databaseGate)
        {
            KeyValuePair<(string Host, int Day), Energy>[] due;
            lock (_pendingGate)
            {
                due = [.. _pending];
                _pending.Clear();
            }
            if (due.Length == 0)
                return;
            try
            {
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                foreach (var ((host, day), energy) in due)
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = """
                        INSERT INTO energy (host, day, cpu, gpu, seconds) VALUES ($host, $day, $cpu, $gpu, $seconds)
                        ON CONFLICT (host, day) DO UPDATE SET cpu = cpu + excluded.cpu, gpu = gpu + excluded.gpu, seconds = seconds + excluded.seconds
                        """;
                    command.Parameters.AddWithValue("$host", host);
                    command.Parameters.AddWithValue("$day", day);
                    command.Parameters.AddWithValue("$cpu", energy.CpuWh);
                    command.Parameters.AddWithValue("$gpu", energy.GpuWh);
                    command.Parameters.AddWithValue("$seconds", energy.Seconds);
                    command.ExecuteNonQuery();
                }
                using var prune = connection.CreateCommand();
                prune.Transaction = transaction;
                prune.CommandText = "DELETE FROM energy WHERE day < $oldest";
                prune.Parameters.AddWithValue("$oldest", _settings.Today.DayNumber - _keepDays);
                prune.ExecuteNonQuery();
                transaction.Commit();
            }
            catch (Exception exception) when (exception is SqliteException or IOException)
            {
                lock (_pendingGate)
                {
                    foreach (var (key, energy) in due)
                        _pending[key] = _pending.GetValueOrDefault(key).Add(energy);
                }
                _logger.LogWarning(exception, "Could not write the power history to {Path}; will retry.", _path);
            }
        }
    }

    /// <summary>Days of "7d" and "30d" or months of "12m", up to today. <paramref name="hostname"/> limits the bars and sums to one computer. Null when the period is not known or the database cannot be read.</summary>
    public PowerReport? Report(string period, string? hostname, IReadOnlyCollection<NodeStatus> nodes)
    {
        var today = _settings.Today;
        DateOnly? start = period switch
        {
            "7d" => today.AddDays(-6),
            "30d" => today.AddDays(-29),
            "12m" => new DateOnly(today.Year, today.Month, 1).AddMonths(-11),
            _ => null
        };
        if (start is not { } from || !Available)
            return null;

        List<(string Host, int Day, Energy Energy)> rows = [];
        DateOnly? since = null;
        try
        {
            lock (_databaseGate)
            {
                using var connection = Open();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT host, day, cpu, gpu, seconds FROM energy WHERE day >= $from";
                    command.Parameters.AddWithValue("$from", from.DayNumber);
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                        rows.Add((reader.GetString(0), reader.GetInt32(1), new Energy(reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4))));
                }
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = "SELECT MIN(day) FROM energy WHERE cpu + gpu > 0";
                    if (command.ExecuteScalar() is long first)
                        since = DateOnly.FromDayNumber((int)first);
                }
                lock (_pendingGate)
                    rows.AddRange(_pending.Where(entry => entry.Key.Day >= from.DayNumber).Select(entry => (entry.Key.Host, entry.Key.Day, entry.Value)));
                // Nothing may have reached the database yet.
                if (since is null && rows.Where(row => row.Energy.CpuWh + row.Energy.GpuWh > 0).Select(row => (int?)row.Day).Min() is { } newest)
                    since = DateOnly.FromDayNumber(newest);
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            _logger.LogWarning(exception, "Could not read the power history in {Path}.", _path);
            return null;
        }

        var file = _settings.Current;
        var settings = (file.Computers ?? []).ToDictionary(computer => computer.Name, StringComparer.OrdinalIgnoreCase);
        Use UseOf((string Host, int Day, Energy Energy) row)
        {
            var computer = settings.GetValueOrDefault(row.Host);
            var rest = (computer?.RestWatts ?? 0) * row.Energy.Seconds / 3600;
            var day = DateOnly.FromDayNumber(row.Day);
            return new Use(row.Energy.CpuWh, row.Energy.GpuWh, rest, row.Energy.Seconds,
                (PowerSettings.PriceOn(computer?.Prices, day) ?? PowerSettings.PriceOn(file.Prices, day)) * (row.Energy.CpuWh + row.Energy.GpuWh + rest) / 1000);
        }
        var used = rows.Select(row => (row.Host, row.Day, Use: UseOf(row))).ToArray();

        List<PowerComputer> computers = [];
        List<string> notMeasured = [];
        foreach (var host in nodes.Select(node => node.Hostname).Concat(used.Select(row => row.Host)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var node = nodes.FirstOrDefault(node => node.Hostname.Equals(host, StringComparison.OrdinalIgnoreCase));
            var now = node is { Status: "ONLINE", Latest: { } latest } ? ChartPower.From(latest) : null;
            var mine = used.Where(row => row.Host.Equals(host, StringComparison.OrdinalIgnoreCase)).ToArray();
            var total = Sum(mine.Select(row => row.Use));
            var rest = settings.GetValueOrDefault(host)?.RestWatts ?? 0;
            if (now is null && total.CpuWh + total.GpuWh + total.RestWh <= 0 && (rest <= 0 || node is null))
            {
                if (node is not null)
                    notMeasured.Add(host);
                continue;
            }
            computers.Add(new PowerComputer(host, node?.Status == "ONLINE" ? Math.Round((now?.Total ?? 0) + rest, 1) : null, rest,
                total.Seconds > 0 ? Math.Round(total.Wh / (total.Seconds / 3600), 1) : null, now?.CpuWatts is not null || total.CpuWh > 0, now?.GpuWatts is not null || total.GpuWh > 0,
                Amount(Sum(mine.Where(row => row.Day == today.DayNumber).Select(row => row.Use))), Amount(total)));
        }

        bool Chosen(string host) => string.IsNullOrEmpty(hostname) || host.Equals(hostname, StringComparison.OrdinalIgnoreCase);
        var shown = used.Where(row => Chosen(row.Host)).ToArray();
        List<PowerBar> bars = [];
        for (var bar = from; bar <= today;)
        {
            var next = period == "12m" ? bar.AddMonths(1) : bar.AddDays(1);
            var sum = Sum(shown.Where(row => row.Day >= bar.DayNumber && row.Day < next.DayNumber).Select(row => row.Use));
            bars.Add(new PowerBar(bar, Kwh(sum.CpuWh), Kwh(sum.GpuWh), Kwh(sum.RestWh), Money(sum.Cost)));
            bar = next;
        }
        var online = computers.Where(computer => Chosen(computer.Hostname) && computer.NowWatts is not null).ToArray();
        return new PowerReport(period, PowerSettings.CurrencyOf(file), since, online.Length == 0 ? null : Math.Round(online.Sum(computer => computer.NowWatts!.Value), 1),
            Amount(Sum(shown.Where(row => row.Day == today.DayNumber).Select(row => row.Use))), Amount(Sum(shown.Select(row => row.Use))),
            [.. bars], [.. computers.OrderByDescending(computer => computer.Total.Kwh).ThenBy(computer => computer.Hostname, StringComparer.OrdinalIgnoreCase)], [.. notMeasured]);
    }

    private static Use Sum(IEnumerable<Use> uses) => uses.Aggregate(new Use(0, 0, 0, 0, null), (sum, use) => new Use(sum.CpuWh + use.CpuWh, sum.GpuWh + use.GpuWh,
        sum.RestWh + use.RestWh, sum.Seconds + use.Seconds, use.Cost is null ? sum.Cost : (sum.Cost ?? 0) + use.Cost));

    private static PowerAmount Amount(Use use) => new(Kwh(use.Wh), Money(use.Cost));

    private static double Kwh(double wattHours) => Math.Round(wattHours / 1000, 4);

    private static double? Money(double? cost) => cost is { } amount ? Math.Round(amount, 4) : null;

    private int DayOf(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).DateTime).DayNumber;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private readonly record struct Energy(double CpuWh, double GpuWh, double Seconds)
    {
        public Energy Add(Energy other) => new(CpuWh + other.CpuWh, GpuWh + other.GpuWh, Seconds + other.Seconds);
    }

    private readonly record struct Use(double CpuWh, double GpuWh, double RestWh, double Seconds, double? Cost)
    {
        public double Wh => CpuWh + GpuWh + RestWh;
    }
}

internal sealed class CombinedHistory(params IMetricHistory[] parts) : IMetricHistory
{
    public void Record(string hostname, DateTimeOffset receivedAt, MetricSample sample)
    {
        foreach (var part in parts)
            part.Record(hostname, receivedAt, sample);
    }
}
