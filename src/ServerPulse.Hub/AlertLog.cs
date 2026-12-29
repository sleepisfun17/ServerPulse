using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ServerPulse.Hub;

/// <summary>The finished alerts of one computer or network check in a period, without the expected ones.</summary>
/// <param name="Source">See <see cref="AlertLog.SourceOf"/>.</param>
internal sealed record AlertTotal(string Source, string Hostname, int Count, long TotalSeconds, long LongestSeconds);

internal sealed record AlertSource(string Source, string Hostname);

/// <param name="Count">Matching entries; <paramref name="Entries"/> holds the newest of them.</param>
internal sealed record AlertHistoryPage(FinishedAlert[] Entries, int Count, int ExpectedCount, AlertTotal[] Totals, AlertSource[] Sources, string[] Types);

internal sealed record AlertHistoryFilter(int Days, string? Source = null, string? Type = null, bool ShowExpected = true, int Limit = 100);

/// <summary>
/// Every finished alert of the last <see cref="HistoryOptions.AlertDays"/> days, in the same database file as the chart history.
/// <see cref="AlertCenter"/> is the only one that writes to it.
/// </summary>
internal sealed class AlertLog
{
    public const int MaxNoteLength = 120;
    public const int MaxLimit = 5000;
    /// <summary>A computer whose service stops and starts all day must not fill the disk.</summary>
    internal const int MaxEntries = 50_000;
    /// <summary>Alerts that started this close together usually have one cause, such as a router restart.</summary>
    internal const int NearbySeconds = 300;
    private const string CheckPrefix = "check:";
    private const string NodePrefix = "node:";
    private readonly string _connectionString;
    private readonly string _path;
    private readonly int _days;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;

    public AlertLog(string path, int days, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _days = days;
        _clock = clock;
        _logger = logger;
        // The chart history writes to the same file for a moment at a time; wait for it, but not for long.
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5 }.ToString();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS alert (
                    key INTEGER PRIMARY KEY AUTOINCREMENT,
                    id TEXT NOT NULL,
                    source TEXT NOT NULL COLLATE NOCASE,
                    host TEXT NOT NULL,
                    type TEXT NOT NULL,
                    subject TEXT,
                    started INTEGER NOT NULL,
                    ended INTEGER NOT NULL,
                    cause TEXT,
                    value REAL,
                    threshold REAL,
                    note TEXT,
                    expected INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (id, ended));
                CREATE INDEX IF NOT EXISTS alert_started ON alert (started);
                CREATE INDEX IF NOT EXISTS alert_ended ON alert (ended);
                """;
            command.ExecuteNonQuery();
            Available = true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            _logger.LogWarning(exception, "The alert history in {Path} could not be opened; only the newest alerts are kept.", path);
        }
    }

    public bool Available { get; }

    /// <summary>A computer and a network check can have the same name, so the kind is part of the key.</summary>
    public static string SourceOf(string hostname, string type) => (AlertCenter.IsNetworkCheck(type) ? CheckPrefix : NodePrefix) + hostname;

    /// <summary>Stores finished alerts and removes what is too old. False when nothing was stored; the caller keeps them and tries again.</summary>
    public bool Add(IReadOnlyCollection<FinishedAlert> alerts)
    {
        if (!Available)
            return false;
        try
        {
            using var connection = Open();
            using var transaction = connection.BeginTransaction();
            foreach (var alert in alerts)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                // The same entry can arrive twice when the Hub stopped before it noted that it was stored.
                insert.CommandText = """
                    INSERT OR IGNORE INTO alert (id, source, host, type, subject, started, ended, cause, value, threshold, note, expected)
                    VALUES ($id, $source, $host, $type, $subject, $started, $ended, $cause, $value, $threshold, $note, $expected)
                    """;
                insert.Parameters.AddWithValue("$id", alert.Id);
                insert.Parameters.AddWithValue("$source", SourceOf(alert.Hostname, alert.Type));
                insert.Parameters.AddWithValue("$host", alert.Hostname);
                insert.Parameters.AddWithValue("$type", alert.Type);
                insert.Parameters.AddWithValue("$subject", (object?)alert.Subject ?? DBNull.Value);
                insert.Parameters.AddWithValue("$started", alert.StartedAtUtc.ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("$ended", alert.EndedAtUtc.ToUnixTimeMilliseconds());
                insert.Parameters.AddWithValue("$cause", (object?)alert.Cause ?? DBNull.Value);
                insert.Parameters.AddWithValue("$value", (object?)alert.Value ?? DBNull.Value);
                insert.Parameters.AddWithValue("$threshold", (object?)alert.Limit ?? DBNull.Value);
                insert.Parameters.AddWithValue("$note", (object?)alert.Note ?? DBNull.Value);
                insert.Parameters.AddWithValue("$expected", alert.Expected ? 1 : 0);
                insert.ExecuteNonQuery();
            }
            using var prune = connection.CreateCommand();
            prune.Transaction = transaction;
            prune.CommandText = """
                DELETE FROM alert WHERE ended < $oldest
                    OR key <= (SELECT key FROM alert ORDER BY key DESC LIMIT 1 OFFSET $max)
                """;
            prune.Parameters.AddWithValue("$oldest", Since(_days));
            prune.Parameters.AddWithValue("$max", MaxEntries);
            prune.ExecuteNonQuery();
            transaction.Commit();
            return true;
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            _logger.LogWarning(exception, "Could not write the alert history to {Path}; will retry.", _path);
            return false;
        }
    }

    /// <summary>The alerts that ended last.</summary>
    public FinishedAlert[] Newest(int count)
    {
        if (!Available)
            return [];
        try
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {Columns}, 0 FROM alert a WHERE ended >= $since ORDER BY ended DESC, key DESC LIMIT $count";
            command.Parameters.AddWithValue("$since", Since(_days));
            command.Parameters.AddWithValue("$count", count);
            return Read(command);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            _logger.LogWarning(exception, "Could not read the alert history in {Path}.", _path);
            return [];
        }
    }

    /// <summary>One page for the dashboard; null when the database cannot be read.</summary>
    public AlertHistoryPage? Query(AlertHistoryFilter filter)
    {
        if (!Available)
            return null;
        try
        {
            using var connection = Open();
            // One transaction, so that the numbers fit the entries.
            using var transaction = connection.BeginTransaction(deferred: true);
            SqliteCommand Command(string sql)
            {
                var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                command.Parameters.AddWithValue("$since", Since(Math.Min(filter.Days, _days)));
                command.Parameters.AddWithValue("$source", (object?)filter.Source ?? DBNull.Value);
                command.Parameters.AddWithValue("$type", (object?)filter.Type ?? DBNull.Value);
                return command;
            }
            const string where = "ended >= $since AND ($source IS NULL OR source = $source) AND ($type IS NULL OR type = $type)";

            using var list = Command($"""
                SELECT {Columns}, (SELECT COUNT(*) FROM alert b WHERE b.started BETWEEN a.started - $near AND a.started + $near AND b.key <> a.key)
                FROM alert a WHERE {where} AND ($all = 1 OR expected = 0) ORDER BY started DESC, key DESC LIMIT $limit
                """);
            list.Parameters.AddWithValue("$near", NearbySeconds * 1000L);
            list.Parameters.AddWithValue("$all", filter.ShowExpected ? 1 : 0);
            list.Parameters.AddWithValue("$limit", Math.Clamp(filter.Limit, 1, MaxLimit));
            var entries = Read(list);

            var expected = 0;
            var unexpected = 0;
            List<AlertTotal> totals = [];
            using (var command = Command($"SELECT source, MAX(host), expected, COUNT(*), SUM(ended - started), MAX(ended - started) FROM alert WHERE {where} GROUP BY source, expected ORDER BY COUNT(*) DESC, source"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (reader.GetInt32(2) != 0)
                    {
                        expected += reader.GetInt32(3);
                        continue;
                    }
                    unexpected += reader.GetInt32(3);
                    totals.Add(new AlertTotal(reader.GetString(0), reader.GetString(1), reader.GetInt32(3), reader.GetInt64(4) / 1000, reader.GetInt64(5) / 1000));
                }
            }

            // The choices do not depend on the filters, so a filter that finds nothing can always be changed back.
            List<AlertSource> sources = [];
            using (var command = Command("SELECT source, MAX(host) FROM alert GROUP BY source ORDER BY source"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    sources.Add(new AlertSource(reader.GetString(0), reader.GetString(1)));
            }
            List<string> types = [];
            using (var command = Command("SELECT DISTINCT type FROM alert ORDER BY type"))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                    types.Add(reader.GetString(0));
            }
            return new AlertHistoryPage(entries, unexpected + (filter.ShowExpected ? expected : 0), expected, [.. totals], [.. sources], [.. types]);
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            _logger.LogWarning(exception, "Could not read the alert history in {Path}.", _path);
            return null;
        }
    }

    /// <summary>Sets the note and the expected mark of an entry, and of those that started around the same time. False when it does not exist.</summary>
    public bool Edit(long key, bool nearby, string? note, bool expected) =>
        Change("UPDATE alert SET note = $note, expected = $expected", key, nearby, command =>
        {
            command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            command.Parameters.AddWithValue("$expected", expected ? 1 : 0);
        });

    public bool Remove(long key, bool nearby) => Change("DELETE FROM alert", key, nearby);

    /// <summary>A note as it is stored: one line, or null when it is empty.</summary>
    public static string? CleanNote(string? note)
    {
        var clean = string.Concat((note ?? "").Select(character => char.IsControl(character) ? ' ' : character)).Trim();
        return clean.Length == 0 ? null : clean;
    }

    private bool Change(string action, long key, bool nearby, Action<SqliteCommand>? parameters = null)
    {
        if (!Available)
            return false;
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = action + (nearby
            ? " WHERE started BETWEEN (SELECT started FROM alert WHERE key = $key) - $near AND (SELECT started FROM alert WHERE key = $key) + $near"
            : " WHERE key = $key");
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$near", NearbySeconds * 1000L);
        parameters?.Invoke(command);
        return command.ExecuteNonQuery() > 0;
    }

    private const string Columns = "key, id, host, type, subject, started, ended, cause, value, threshold, note, expected";

    private static FinishedAlert[] Read(SqliteCommand command)
    {
        List<FinishedAlert> result = [];
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new FinishedAlert(reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(4),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
                Text(7), Number(8), Number(9), Text(10), reader.GetInt32(11) != 0, reader.GetInt64(0), Convert.ToInt32(reader.GetValue(12), CultureInfo.InvariantCulture)));
        }
        return [.. result];

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
        double? Number(int column) => reader.IsDBNull(column) ? null : reader.GetDouble(column);
    }

    private long Since(int days) => _clock.GetUtcNow().AddDays(-days).ToUnixTimeMilliseconds();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }
}
