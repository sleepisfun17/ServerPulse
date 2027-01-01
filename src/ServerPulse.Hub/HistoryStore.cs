using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class HistoryOptions
{
    /// <summary>How long one-minute averages and peaks are kept.</summary>
    public int MinuteDays { get; set; } = 7;

    /// <summary>How long ten-minute averages and peaks are kept.</summary>
    public int TenMinuteDays { get; set; } = 30;

    /// <summary>How long finished alerts are kept.</summary>
    public int AlertDays { get; set; } = 365;

    /// <summary>How long the energy used per day is kept.</summary>
    public int PowerDays { get; set; } = 1825;

    public bool Enabled { get; set; } = true;

    public void Validate()
    {
        if (MinuteDays is < 1 or > 365 || TenMinuteDays is < 1 or > 365 || TenMinuteDays < MinuteDays)
            throw new InvalidOperationException("Hub:History:MinuteDays and TenMinuteDays must be 1-365 and TenMinuteDays at least MinuteDays.");
        if (AlertDays is < 1 or > 3650)
            throw new InvalidOperationException("Hub:History:AlertDays must be 1-3650.");
        if (PowerDays is < 31 or > 7300)
            throw new InvalidOperationException("Hub:History:PowerDays must be 31-7300.");
    }
}

internal interface IMetricHistory
{
    void Record(string hostname, DateTimeOffset receivedAt, MetricSample sample);
}

internal sealed record HistoryResponse(string Hostname, string Range, int StepSeconds, long FromUnix, long ToUnix,
    Dictionary<string, double[][]> Series);

/// <summary>
/// Chart history in SQLite. Every accepted sample is folded into one-minute buckets in memory (average, peak and count per
/// metric); completed minutes are written to the database, and ten-minute buckets are derived from them later. Detailed
/// one-hour charts still come from the live in-memory ring; this store answers 24 hour, 7 day and 30 day ranges.
/// </summary>
internal sealed class HistoryStore : IMetricHistory, IDisposable
{
    private const int MaxKeys = 16;
    private const int MaxPoints = 600;
    /// <summary>Different metrics one computer can record per day. A large Hyper-V host needs about half; without a limit, an Agent that invents names fills the disk.</summary>
    internal const int MaxSeriesPerHost = 400;
    private const int MaxKeyLength = 128;
    private readonly object _pendingGate = new();
    private readonly object _databaseGate = new();
    private readonly Dictionary<(string Host, long Minute), Dictionary<string, Accumulator>> _pending = [];
    private readonly string _connectionString;
    private readonly string _path;
    private readonly HistoryOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<HistoryStore> _logger;
    // Guarded by _pendingGate.
    private readonly Dictionary<string, HashSet<string>> _series = [];
    private long _seriesDay;
    private long _lastRolledBucket;
    private bool _available;

    public HistoryStore(string path, HistoryOptions options, TimeProvider clock, ILogger<HistoryStore> logger)
    {
        _path = path;
        _options = options;
        _clock = clock;
        _logger = logger;
        // No connection pool: a pooled connection would keep the file open after the store is disposed.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            lock (_databaseGate)
            {
                using var connection = Open();
                Execute(connection, "PRAGMA journal_mode=WAL");
                Execute(connection, """
                    CREATE TABLE IF NOT EXISTS rollup (
                        tier INTEGER NOT NULL,
                        host TEXT NOT NULL,
                        bucket INTEGER NOT NULL,
                        key TEXT NOT NULL,
                        avg REAL NOT NULL,
                        max REAL NOT NULL,
                        n INTEGER NOT NULL,
                        PRIMARY KEY (tier, host, bucket, key)) WITHOUT ROWID
                    """);
                using var last = connection.CreateCommand();
                last.CommandText = "SELECT COALESCE(MAX(bucket), 0) FROM rollup WHERE tier = 600";
                _lastRolledBucket = Convert.ToInt64(last.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
            _available = true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            _logger.LogWarning(exception, "The history database at {Path} could not be opened; charts longer than one hour are unavailable.", path);
        }
    }

    public bool Available => _available;

    public long SizeBytes
    {
        get
        {
            long total = 0;
            foreach (var file in new[] { _path, _path + "-wal" })
            {
                if (File.Exists(file))
                    total += new FileInfo(file).Length;
            }
            return total;
        }
    }

    public void Record(string hostname, DateTimeOffset receivedAt, MetricSample sample)
    {
        if (!_available)
            return;
        var minute = receivedAt.ToUnixTimeSeconds() / 60 * 60;
        var full = false;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue((hostname, minute), out var keys))
                _pending[(hostname, minute)] = keys = [];
            if (minute / 86400 != _seriesDay)
            {
                _seriesDay = minute / 86400;
                _series.Clear();
            }
            if (!_series.TryGetValue(hostname, out var known))
                _series[hostname] = known = [];
            var before = known.Count;
            Add("cpu", sample.Cpu.UsagePercent);
            Add("mem", sample.Memory.UsedPercent);
            foreach (var disk in sample.Disks ?? [])
            {
                Add($"disk:{disk.Drive}:read", disk.ReadMbPerSecond);
                Add($"disk:{disk.Drive}:write", disk.WriteMbPerSecond);
            }
            foreach (var gpu in sample.Gpus ?? [])
            {
                Add($"gpu:{gpu.Id}:use", gpu.UsagePercent);
                if (gpu.MemoryUsedGb is { } used && gpu.MemoryTotalGb is > 0 and var total)
                    Add($"gpu:{gpu.Id}:mem", Math.Min(100, used / total * 100));
            }
            foreach (var temperature in ChartPoint.ReadTemperatures(sample))
                Add($"temp:{temperature.Id}", temperature.Celsius);
            var power = ChartPower.From(sample);
            Add("power:cpu", power?.CpuWatts);
            Add("power:gpu", power?.GpuWatts);
            Add("pagefile", sample.Extras?.PageFileUsedPercent);
            Add("queue", sample.Extras?.ProcessorQueueLength);
            foreach (var adapter in sample.Network ?? [])
            {
                Add($"net:{adapter.Id}:down", adapter.DownloadMbPerSecond);
                Add($"net:{adapter.Id}:up", adapter.UploadMbPerSecond);
            }
            full = before < MaxSeriesPerHost && known.Count == MaxSeriesPerHost;

            void Add(string name, double? value)
            {
                if (name.Length <= MaxKeyLength && (known.Contains(name) || value is not null && known.Count < MaxSeriesPerHost && known.Add(name)))
                    HistoryStore.Add(keys, name, value);
            }
        }
        if (full)
            _logger.LogWarning("{Hostname} reported {Limit} different metrics today; the chart history of any further ones is not kept until tomorrow.", hostname, MaxSeriesPerHost);
    }

    /// <summary>Records readings that are not part of a computer's report (for example ping results) under a pseudo host name.</summary>
    public void RecordValues(string host, DateTimeOffset at, IEnumerable<(string Key, double? Value)> values)
    {
        if (!_available)
            return;
        var minute = at.ToUnixTimeSeconds() / 60 * 60;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue((host, minute), out var keys))
                _pending[(host, minute)] = keys = [];
            foreach (var (key, value) in values)
                Add(keys, key, value);
        }
    }

    /// <summary>Writes finished minutes (or every minute, at shutdown) to the database.</summary>
    public void Flush(bool everything = false)
    {
        if (!_available)
            return;
        List<KeyValuePair<(string Host, long Minute), Dictionary<string, Accumulator>>> due;
        var currentMinute = _clock.GetUtcNow().ToUnixTimeSeconds() / 60 * 60;
        lock (_pendingGate)
        {
            due = _pending.Where(entry => everything || entry.Key.Minute < currentMinute).ToList();
            foreach (var entry in due)
                _pending.Remove(entry.Key);
        }
        if (due.Count == 0)
            return;

        try
        {
            lock (_databaseGate)
            {
                using var connection = Open();
                using var transaction = connection.BeginTransaction();
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = """
                    INSERT INTO rollup (tier, host, bucket, key, avg, max, n) VALUES (60, $host, $bucket, $key, $avg, $max, $n)
                    ON CONFLICT (tier, host, bucket, key) DO UPDATE SET
                        avg = (avg * n + excluded.avg * excluded.n) / (n + excluded.n),
                        max = MAX(max, excluded.max),
                        n = n + excluded.n
                    """;
                var host = command.Parameters.Add("$host", SqliteType.Text);
                var bucket = command.Parameters.Add("$bucket", SqliteType.Integer);
                var key = command.Parameters.Add("$key", SqliteType.Text);
                var average = command.Parameters.Add("$avg", SqliteType.Real);
                var peak = command.Parameters.Add("$max", SqliteType.Real);
                var count = command.Parameters.Add("$n", SqliteType.Integer);
                foreach (var ((hostname, minute), keys) in due)
                {
                    foreach (var (name, accumulator) in keys)
                    {
                        host.Value = hostname;
                        bucket.Value = minute;
                        key.Value = name;
                        average.Value = accumulator.Sum / accumulator.Count;
                        peak.Value = accumulator.Max;
                        count.Value = accumulator.Count;
                        command.ExecuteNonQuery();
                    }
                }
                transaction.Commit();
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            // Keep the data for the next attempt instead of dropping it.
            lock (_pendingGate)
            {
                foreach (var (entry, keys) in due)
                    Merge(entry, keys);
            }
            _logger.LogWarning(exception, "Could not write chart history to {Path}; will retry.", _path);
        }
    }

    /// <summary>Builds finished ten-minute buckets from the one-minute rows and deletes data past retention.</summary>
    public void Maintain()
    {
        if (!_available)
            return;
        var now = _clock.GetUtcNow().ToUnixTimeSeconds();
        var currentTen = now / 600 * 600;
        try
        {
            lock (_databaseGate)
            {
                using var connection = Open();
                // Start at the last bucket again: it may have been built before its final minute arrived.
                var from = _lastRolledBucket == 0 ? 0 : _lastRolledBucket;
                if (currentTen > from || _lastRolledBucket == 0)
                {
                    using var roll = connection.CreateCommand();
                    roll.CommandText = """
                        INSERT INTO rollup (tier, host, bucket, key, avg, max, n)
                        SELECT 600, host, bucket / 600 * 600, key, SUM(avg * n) / SUM(n), MAX(max), SUM(n)
                        FROM rollup WHERE tier = 60 AND bucket >= $from AND bucket < $to
                        GROUP BY host, bucket / 600 * 600, key
                        ON CONFLICT (tier, host, bucket, key) DO UPDATE SET avg = excluded.avg, max = excluded.max, n = excluded.n
                        """;
                    roll.Parameters.AddWithValue("$from", from);
                    roll.Parameters.AddWithValue("$to", currentTen);
                    roll.ExecuteNonQuery();
                    using var newest = connection.CreateCommand();
                    newest.CommandText = "SELECT COALESCE(MAX(bucket), 0) FROM rollup WHERE tier = 600";
                    _lastRolledBucket = Convert.ToInt64(newest.ExecuteScalar(), CultureInfo.InvariantCulture);
                }

                using var prune = connection.CreateCommand();
                prune.CommandText = "DELETE FROM rollup WHERE (tier = 60 AND bucket < $minute) OR (tier = 600 AND bucket < $ten)";
                prune.Parameters.AddWithValue("$minute", now - _options.MinuteDays * 86400L);
                prune.Parameters.AddWithValue("$ten", now - _options.TenMinuteDays * 86400L);
                prune.ExecuteNonQuery();
            }
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            _logger.LogWarning(exception, "Could not roll up or prune chart history in {Path}.", _path);
        }
    }

    /// <summary>Series for the 24 hour, 7 day or 30 day chart; null when the range or a key is not acceptable.</summary>
    public HistoryResponse? Query(string hostname, string range, IReadOnlyList<string> keys)
    {
        var span = range switch { "24h" => 86400L, "7d" => 7 * 86400L, "30d" => 30 * 86400L, _ => 0L };
        if (span == 0 || keys.Count is 0 or > MaxKeys || keys.Any(key => key.Length is 0 or > MaxKeyLength))
            return null;
        var tier = span <= 86400 ? 60 : 600;
        var to = _clock.GetUtcNow().ToUnixTimeSeconds();
        var from = to - span;
        var step = (int)Math.Max(tier, (long)Math.Ceiling(span / (double)MaxPoints / tier) * tier);
        var series = keys.ToDictionary(key => key, _ => new List<double[]>());
        if (!_available)
            return new HistoryResponse(hostname, range, step, from, to, series.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()));

        lock (_databaseGate)
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            var names = new StringBuilder();
            for (var index = 0; index < keys.Count; index++)
            {
                names.Append(index == 0 ? "$k0" : $",$k{index}");
                command.Parameters.AddWithValue($"$k{index}", keys[index]);
            }
            command.CommandText = $"""
                SELECT key, bucket / $step * $step AS b, SUM(avg * n) / SUM(n), MAX(max)
                FROM rollup WHERE tier = $tier AND host = $host AND bucket >= $from AND key IN ({names})
                GROUP BY key, b ORDER BY b
                """;
            command.Parameters.AddWithValue("$step", step);
            command.Parameters.AddWithValue("$tier", tier);
            command.Parameters.AddWithValue("$host", hostname);
            command.Parameters.AddWithValue("$from", from);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                series[reader.GetString(0)].Add([reader.GetInt64(1), Math.Round(reader.GetDouble(2), 3), Math.Round(reader.GetDouble(3), 3)]);
        }
        return new HistoryResponse(hostname, range, step, from, to, series.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()));
    }

    public void Dispose()
    {
        // Nothing stays open between calls.
    }

    private void Merge((string Host, long Minute) entry, Dictionary<string, Accumulator> keys)
    {
        if (!_pending.TryGetValue(entry, out var existing))
        {
            _pending[entry] = keys;
            return;
        }
        foreach (var (name, accumulator) in keys)
            existing[name] = existing.TryGetValue(name, out var current) ? current.Combine(accumulator) : accumulator;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void Add(Dictionary<string, Accumulator> keys, string name, double? value)
    {
        if (value is not { } number || !double.IsFinite(number))
            return;
        keys[name] = keys.TryGetValue(name, out var current) ? current.Add(number) : new Accumulator(number, number, 1);
    }

    private readonly record struct Accumulator(double Sum, double Max, int Count)
    {
        public Accumulator Add(double value) => new(Sum + value, Math.Max(Max, value), Count + 1);

        public Accumulator Combine(Accumulator other) => new(Sum + other.Sum, Math.Max(Max, other.Max), Count + other.Count);
    }
}

internal sealed class HistoryDatabaseWorker(HistoryStore store, TimeProvider clock, ILogger<HistoryDatabaseWorker> logger, PowerHistory? power = null)
    : RecoverableHubWorker(logger)
{
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        store.Flush(everything: true);
        power?.Flush();
    }

    protected override async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            store.Flush();
            ticks++;
            if (ticks % 4 == 0)
                power?.Flush();
            if (ticks % 20 == 0)
                store.Maintain();
        }
    }
}