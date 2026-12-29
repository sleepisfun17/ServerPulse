using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("serverpulse-history-");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 3, 10, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => _folder.Delete(recursive: true);

    private HistoryStore Create(HistoryOptions? options = null) =>
        new(Path.Combine(_folder.FullName, "history.db"), options ?? new HistoryOptions(), _clock, NullLogger<HistoryStore>.Instance);

    private static MetricSample Sample(double cpu, double? read = null) =>
        TestData.Sample(cpu: cpu, disks: read is null ? null : [TestData.Disk("C:", 50) with { ReadMbPerSecond = read }]);

    [Fact]
    public void MinutesAreAveragedWithPeaksAndSurviveAReopen()
    {
        using (var store = Create())
        {
            store.Record("NODE-A", _clock.GetUtcNow(), Sample(10, read: 4));
            _clock.Advance(TimeSpan.FromSeconds(20));
            store.Record("NODE-A", _clock.GetUtcNow(), Sample(30, read: 8));
            _clock.Advance(TimeSpan.FromMinutes(2));
            store.Flush();
        }

        using var reopened = Create();
        var response = reopened.Query("NODE-A", "24h", ["cpu", "disk:C::read", "mem"])!;
        var cpu = Assert.Single(response.Series["cpu"]);
        Assert.Equal(20, cpu[1]);
        Assert.Equal(30, cpu[2]);
        Assert.Equal(6, Assert.Single(response.Series["disk:C::read"])[1]);
        Assert.Equal(20, Assert.Single(response.Series["mem"])[1]);
        Assert.Equal(0, response.Series["cpu"][0][0] % 60);
    }

    [Fact]
    public void InventedMetricNamesAreLimitedPerComputerAndDay()
    {
        using var store = Create();
        for (var report = 0; report < 5; report++)
        {
            store.Record("NODE-A", _clock.GetUtcNow(), TestData.Sample(cpu: 10, disks: [.. Enumerable.Range(0, 100).Select(number => TestData.Disk($"{report}-{number}", 50) with { ReadMbPerSecond = 1, WriteMbPerSecond = 1 })]));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
        // Known metrics and other computers go on, and the next day starts empty.
        store.Record("NODE-A", _clock.GetUtcNow(), Sample(30));
        store.Record("NODE-B", _clock.GetUtcNow(), Sample(20, read: 5));
        _clock.Advance(TimeSpan.FromMinutes(2));
        store.Flush();

        using (var database = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_folder.FullName, "history.db")};Pooling=False"))
        {
            database.Open();
            using var command = database.CreateCommand();
            command.CommandText = "SELECT COUNT(DISTINCT key) FROM rollup WHERE host = 'NODE-A'";
            Assert.Equal(HistoryStore.MaxSeriesPerHost, Convert.ToInt32(command.ExecuteScalar()));
            command.CommandText = "SELECT COUNT(*) FROM rollup WHERE host = 'NODE-A' AND key = 'cpu' AND tier = 60";
            Assert.Equal(6, Convert.ToInt32(command.ExecuteScalar()));
        }
        Assert.Single(store.Query("NODE-B", "24h", ["disk:C::read"])!.Series["disk:C::read"]);
        Assert.Empty(store.Query("NODE-A", "24h", ["disk:4-1:read"])!.Series.GetValueOrDefault("disk:4-1:read") ?? []);

        _clock.Advance(TimeSpan.FromDays(1));
        store.Record("NODE-A", _clock.GetUtcNow(), TestData.Sample(disks: [TestData.Disk("4-1", 50) with { ReadMbPerSecond = 1 }]));
        _clock.Advance(TimeSpan.FromMinutes(2));
        store.Flush();
        Assert.Single(store.Query("NODE-A", "24h", ["disk:4-1:read"])!.Series["disk:4-1:read"]);
    }

    [Fact]
    public void ARestartMidMinuteMergesWithTheEarlierPart()
    {
        using var store = Create();
        store.Record("NODE-A", _clock.GetUtcNow(), Sample(10));
        store.Flush(everything: true);
        store.Record("NODE-A", _clock.GetUtcNow().AddSeconds(5), Sample(40));
        store.Record("NODE-A", _clock.GetUtcNow().AddSeconds(6), Sample(40));
        store.Flush(everything: true);

        var point = Assert.Single(store.Query("NODE-A", "24h", ["cpu"])!.Series["cpu"]);
        Assert.Equal(30, point[1]);
        Assert.Equal(40, point[2]);
    }

    [Fact]
    public void LongRangesUseTenMinuteBucketsAndKeepPeaks()
    {
        using var store = Create();
        for (var minute = 0; minute < 20; minute++)
        {
            store.Record("NODE-A", _clock.GetUtcNow(), Sample(minute == 7 ? 95 : 10));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
        _clock.Advance(TimeSpan.FromMinutes(10));
        store.Flush();
        store.Maintain();

        var week = store.Query("NODE-A", "7d", ["cpu"])!;
        Assert.True(week.StepSeconds >= 600);
        Assert.Equal(95, week.Series["cpu"].Max(point => point[2]));
        Assert.All(week.Series["cpu"], point => Assert.InRange(point[1], 10, 95));
        Assert.NotEmpty(store.Query("NODE-A", "30d", ["cpu"])!.Series["cpu"]);
        // Another computer's data never mixes in.
        Assert.Empty(store.Query("NODE-B", "7d", ["cpu"])!.Series["cpu"]);
    }

    [Fact]
    public void OldDataIsPrunedAndBadQueriesAreRefused()
    {
        using var store = Create(new HistoryOptions { MinuteDays = 1, TenMinuteDays = 2 });
        store.Record("NODE-A", _clock.GetUtcNow(), Sample(10));
        _clock.Advance(TimeSpan.FromMinutes(2));
        store.Flush();
        Assert.Single(store.Query("NODE-A", "24h", ["cpu"])!.Series["cpu"]);

        _clock.Advance(TimeSpan.FromDays(3));
        store.Maintain();
        Assert.Empty(store.Query("NODE-A", "30d", ["cpu"])!.Series["cpu"]);

        Assert.Null(store.Query("NODE-A", "1h", ["cpu"]));
        Assert.Null(store.Query("NODE-A", "24h", []));
        Assert.Null(store.Query("NODE-A", "24h", Enumerable.Range(0, 17).Select(index => $"k{index}").ToArray()));
        Assert.Null(store.Query("NODE-A", "24h", [new string('x', 129)]));
        Assert.Throws<InvalidOperationException>(() => new HistoryOptions { MinuteDays = 10, TenMinuteDays = 5 }.Validate());
    }

    [Fact]
    public void UnreadableDatabaseDisablesHistoryWithoutStoppingTheHub()
    {
        var path = Path.Combine(_folder.FullName, "broken.db");
        File.WriteAllText(path, "this is not a database");
        using var store = new HistoryStore(path, new HistoryOptions(), _clock, NullLogger<HistoryStore>.Instance);
        Assert.False(store.Available);
        store.Record("NODE-A", _clock.GetUtcNow(), Sample(10));
        store.Flush(everything: true);
        Assert.Empty(store.Query("NODE-A", "24h", ["cpu"])!.Series["cpu"]);
    }
}

public sealed class HistoryEndpointTests : IDisposable
{
    private readonly HubFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task HistoryEndpointValidatesInput()
    {
        using var client = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/nodes/NOPE/history?range=24h&keys=cpu")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/nodes/NODE-A/history?range=1h&keys=cpu")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/nodes/NODE-A/history?range=24h")).StatusCode);
        var response = await client.GetFromJsonAsync<JsonElement>("/api/nodes/node-a/history?range=7d&keys=cpu,mem");
        Assert.Equal("NODE-A", response.GetProperty("hostname").GetString());
        Assert.Equal(JsonValueKind.Array, response.GetProperty("series").GetProperty("cpu").ValueKind);
    }

    [Fact]
    public async Task HistoryFollowsTheViewerLoginSetting()
    {
        using var admin = _factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(_factory.DataDirectory, "setup-code.txt")).Trim();
        await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/settings/view-mode", new { requireViewerLogin = true });
        using var anonymous = _factory.CookieClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/nodes/NODE-A/history?range=24h&keys=cpu")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/nodes/NODE-A/history?range=24h&keys=cpu")).StatusCode);
        var manage = await admin.GetFromJsonAsync<JsonElement>("/api/admin/manage");
        Assert.True(manage.GetProperty("historyBytes").GetInt64() > 0);
    }
}