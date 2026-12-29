using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class AlertHistoryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("serverpulse-alertlog-");
    private readonly FakeTimeProvider _clock = new(TestData.Start);
    private readonly Recorder _sent = new();

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class Recorder : IAlertNotifier
    {
        public List<string> Actions { get; } = [];
        public void Enqueue(AlertTransition transition) => Actions.Add($"{transition.Action} {transition.Alert.Hostname}");
    }

    private string FilePath => Path.Combine(_directory.FullName, "alerts.json");

    private AlertLog Log(int days = 365) => new(Path.Combine(_directory.FullName, "test.db"), days, _clock, NullLogger.Instance);

    private NodeStore Start(AlertLog? log = null) => new(new Dictionary<string, string> { ["NODE-A"] = "General" }, _clock, NullLogger<NodeStore>.Instance,
        notifier: _sent, alertCenter: new AlertCenter(FilePath, NullLogger.Instance, log ?? Log()));

    private static AlertState State(NodeStore store)
    {
        var subscription = store.Subscribe()!;
        store.Unsubscribe(subscription);
        return subscription.Snapshot.Alerts!;
    }

    private void Send(NodeStore store, double used)
    {
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(store.Ingest(TestData.Sample(sampledAt: _clock.GetUtcNow(), disks: [TestData.Disk("C:", used)])));
    }

    private ActiveAlert Raise(NodeStore store, string name)
    {
        var alert = new ActiveAlert($"ping/{name}", name, AlertCenter.PingType, "192.168.1.1", _clock.GetUtcNow());
        store.Publish(new AlertTransition("raised", alert, _clock.GetUtcNow()));
        return alert;
    }

    private void Recover(NodeStore store, ActiveAlert alert) => store.Publish(new AlertTransition("recovered", alert, _clock.GetUtcNow()));

    private void Outage(NodeStore store, string name, int minutes = 4)
    {
        var alert = Raise(store, name);
        _clock.Advance(TimeSpan.FromMinutes(minutes));
        Recover(store, alert);
    }

    private static AlertHistoryPage Page(NodeStore store, int days = 30, string? source = null, string? type = null, bool expected = true, int limit = 100) =>
        store.AlertHistory(new AlertHistoryFilter(days, source, type, expected, limit))!;

    [Fact]
    public void TheHistoryOfAnOlderHubMovesToTheDatabaseOnce()
    {
        File.WriteAllText(FilePath, """
            {"active":[],"muted":[],"history":[
              {"id":"ping/1","hostname":"Router","type":"pingDown","subject":"192.168.1.1","startedAtUtc":"2026-01-02T03:00:00Z","endedAtUtc":"2026-01-02T03:04:00Z","cause":null},
              {"id":"NODE-A/highCpu/","hostname":"NODE-A","type":"highCpu","subject":null,"startedAtUtc":"2026-01-01T03:00:00Z","endedAtUtc":"2026-01-01T03:04:00Z"}]}
            """);
        _clock.SetUtcNow(new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero));
        var store = Start();
        Assert.Equal(["Router", "NODE-A"], State(store).History.Select(alert => alert.Hostname));
        store.Sweep(heartbeat: false);

        using (var saved = JsonDocument.Parse(File.ReadAllText(FilePath)))
            Assert.Equal(0, saved.RootElement.GetProperty("history").GetArrayLength());
        store = Start();
        Assert.Equal(["Router", "NODE-A"], State(store).History.Select(alert => alert.Hostname));
        Assert.Equal(2, Page(store, days: 365).Count);
        Assert.Equal(0, Page(store, days: 30).Count);
    }

    [Fact]
    public void TheHighestReadingIsKeptWithTheLimit()
    {
        var store = Start();
        foreach (var used in new[] { 88.0, 93, 90, 50 })
            Send(store, used);
        var entry = Assert.Single(Page(store).Entries);
        Assert.Equal((93, 85), (entry.Value, entry.Limit));
    }

    [Fact]
    public void FiltersTotalsAndLimitFitTogether()
    {
        var store = Start();
        Outage(store, "Internet", 4);
        _clock.Advance(TimeSpan.FromHours(1));
        Outage(store, "internet", 10);
        Outage(store, "NODE-A", 1);
        Send(store, 90);
        Send(store, 50);

        var page = Page(store, limit: 2);
        Assert.Equal((4, 2), (page.Count, page.Entries.Length));
        Assert.Equal("driveCapacity", page.Entries[0].Type);
        var internet = page.Totals[0];
        Assert.Equal((2, 14 * 60, 10 * 60), (internet.Count, internet.TotalSeconds, internet.LongestSeconds));
        // The computer and the check with the same name stay apart.
        Assert.Contains("node:NODE-A", page.Sources.Select(source => source.Source));
        Assert.Contains("check:NODE-A", page.Sources.Select(source => source.Source));
        Assert.Equal(1, Page(store, source: "node:NODE-A").Count);

        var none = Page(store, source: "node:NODE-A", type: AlertCenter.PingType);
        Assert.Equal((0, 3), (none.Count, none.Sources.Length));
        Assert.Equal(2, none.Types.Length);
    }

    [Fact]
    public void AnEntryAndItsNeighboursCanBeMarkedAndRemoved()
    {
        var store = Start();
        Outage(store, "Router");
        Outage(store, "Internet");
        _clock.Advance(TimeSpan.FromHours(1));
        Outage(store, "Web");
        var router = Page(store).Entries.Single(entry => entry.Hostname == "Router");
        Assert.Equal(1, router.Nearby);

        Assert.True(store.ChangeAlertHistory(log => log.Edit(router.Key, nearby: true, "Router restart", expected: true)));
        var page = Page(store);
        Assert.Equal((3, 2, "Web"), (page.Count, page.ExpectedCount, Assert.Single(page.Totals).Hostname));
        Assert.Equal(1, Page(store, expected: false).Count);
        Assert.Equal(2, State(store).History.Count(entry => entry is { Expected: true, Note: "Router restart" }));

        Assert.True(store.ChangeAlertHistory(log => log.Remove(router.Key, nearby: false)));
        Assert.False(store.ChangeAlertHistory(log => log.Remove(router.Key, nearby: true)));
        Assert.Equal(["Web", "Internet"], State(store).History.Select(entry => entry.Hostname));
        Assert.True(store.ChangeAlertHistory(log => log.Remove(Page(store).Entries[1].Key, nearby: true)));
        Assert.Equal("Web", Assert.Single(Page(Start()).Entries).Hostname);
    }

    [Fact]
    public void OldEntriesAreRemovedAndTheOverviewGetsOnlyTheNewest()
    {
        var log = Log(days: 10);
        var store = Start(log);
        Outage(store, "Old");
        _clock.Advance(TimeSpan.FromDays(11));
        for (var index = 0; index < AlertCenter.RecentCount + 2; index++)
            Outage(store, $"New {index}");
        Assert.Equal(AlertCenter.RecentCount, State(store).History.Length);
        Assert.Equal("New 6", State(store).History[0].Hostname);
        Assert.DoesNotContain(Page(store, days: 365).Sources, source => source.Hostname == "Old");
    }

    [Fact]
    public void WithoutADatabaseFinishedAlertsWaitInTheFile()
    {
        var blocked = Path.Combine(_directory.FullName, "blocked.db");
        Directory.CreateDirectory(blocked);
        var broken = new AlertLog(blocked, 365, _clock, NullLogger.Instance);
        Assert.False(broken.Available);
        var store = Start(broken);
        Outage(store, "Router");
        Assert.Single(State(store).History);
        Assert.Null(store.AlertHistory(new AlertHistoryFilter(30)));

        store = Start();
        Outage(store, "Internet");
        Assert.Equal(2, Page(store).Count);
    }

    [Fact]
    public void APauseIsSilentAndMarksWhatBeganAndEndedInIt()
    {
        var store = Start();
        var before = Raise(store, "Before");
        Assert.True(store.PauseAlerts(AlertPause.Checks, null, TimeSpan.FromMinutes(30), "Router restart"));
        Outage(store, "Router");
        Recover(store, before);
        // A computer is not covered by a pause for the network checks.
        Send(store, 90);
        Assert.Equal(["raised Before", "raised NODE-A"], _sent.Actions);

        var entries = Page(store).Entries.ToDictionary(entry => entry.Hostname);
        Assert.Equal((true, "Router restart"), (entries["Router"].Expected, entries["Router"].Note));
        Assert.Equal((false, null), (entries["Before"].Expected, entries["Before"].Note));
    }

    [Fact]
    public void AProblemThatOutlastsItsPauseIsReportedEvenAfterARestart()
    {
        var store = Start();
        Assert.True(store.PauseAlerts(AlertPause.All, null, TimeSpan.FromMinutes(30), "Work"));
        var alert = Raise(store, "Router");
        Assert.True(Assert.Single(State(store).Active).Expected);
        store = Start();
        store.DropUnwatchedAlerts([alert.Id]);
        store.Sweep(heartbeat: false);
        Assert.Empty(_sent.Actions);

        _clock.Advance(TimeSpan.FromMinutes(31));
        store.Sweep(heartbeat: false);
        store.Sweep(heartbeat: false);
        Assert.Equal(1, _sent.Actions.Count(action => action == "raised Router"));
        Assert.Empty(State(store).Pauses!);
        Recover(store, alert);
        Assert.Contains("recovered Router", _sent.Actions);
        Assert.False(Page(store).Entries.Single(entry => entry.Hostname == "Router").Expected);
    }

    [Fact]
    public void APauseCanBeReplacedAndEndedEarlyAndHoldsBackAMuteThatRunsOut()
    {
        var store = Start();
        var alert = Raise(store, "Router");
        store.MuteAlert(alert.Id, TimeSpan.FromMinutes(10));
        store.PauseAlerts(AlertPause.Checks, null, TimeSpan.FromMinutes(30), null);
        store.PauseAlerts(AlertPause.Checks, null, TimeSpan.FromMinutes(120), null);
        Assert.Single(State(store).Pauses!);
        _clock.Advance(TimeSpan.FromMinutes(31));
        store.Sweep(heartbeat: false);
        Assert.Equal(1, _sent.Actions.Count(action => action == "raised Router"));

        Assert.False(store.ResumeAlerts(AlertPause.All, null));
        Assert.True(store.ResumeAlerts(AlertPause.Checks, null));
        store.Sweep(heartbeat: false);
        Assert.Equal(2, _sent.Actions.Count(action => action == "raised Router"));
    }

    [Fact]
    public void AComputerPauseNeedsAKnownComputerAndLeavesWithIt()
    {
        var store = Start();
        Assert.False(store.PauseAlerts(AlertPause.Node, "NODE-X", TimeSpan.FromMinutes(30), null));
        Assert.True(store.PauseAlerts(AlertPause.Node, "node-a", TimeSpan.FromMinutes(30), null));
        Assert.Equal("NODE-A", Assert.Single(State(store).Pauses!).Hostname);
        Send(store, 90);
        Raise(store, "NODE-A");
        Assert.Equal(["raised NODE-A"], _sent.Actions);
        store.RemoveNode("NODE-A");
        Assert.Empty(State(store).Pauses!);
    }

    [Fact]
    public async Task ViewersCanReadTheHistoryAndOnlyAdministratorsChangeIt()
    {
        using var factory = new HubFactory();
        using var admin = factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        var store = factory.Services.GetRequiredService<NodeStore>();
        store.Ingest(TestData.Sample(sampledAt: DateTimeOffset.UtcNow, disks: [TestData.Disk("C:", 90)]));
        store.Ingest(TestData.Sample(sampledAt: DateTimeOffset.UtcNow.AddSeconds(1), disks: [TestData.Disk("C:", 50)]));
        using var viewer = factory.CookieClient();

        async Task<HttpStatusCode> Post(HttpClient client, string action, object body)
        {
            using var response = await client.SendJsonAsync(HttpMethod.Post, $"/api/admin/alerts/{action}", body);
            return response.StatusCode;
        }
        async Task<JsonElement> Read(string query = "") =>
            JsonDocument.Parse(await viewer.GetStringAsync("/api/alerts/history" + query)).RootElement;

        var entry = (await Read()).GetProperty("entries")[0];
        var key = entry.GetProperty("key").GetInt64();
        Assert.Equal((90, 85), (entry.GetProperty("value").GetDouble(), entry.GetProperty("limit").GetDouble()));
        Assert.Equal(1, (await Read("?days=7&source=node:NODE-A&type=driveCapacity&expected=false&limit=5")).GetProperty("count").GetInt32());
        using (var tooLong = await viewer.GetAsync("/api/alerts/history?days=9999"))
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        foreach (var action in new[] { "history/edit", "history/remove", "pause", "resume" })
            Assert.Equal(HttpStatusCode.Unauthorized, await Post(viewer, action, new { key }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(admin, "history/edit", new { key, note = new string('x', 121) }));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "history/edit", new { key, note = " Moved\nfiles ", expected = true }));
        entry = (await Read()).GetProperty("entries")[0];
        Assert.Equal(("Moved files", true), (entry.GetProperty("note").GetString(), entry.GetProperty("expected").GetBoolean()));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "history/remove", new { key }));
        Assert.Equal(HttpStatusCode.NotFound, await Post(admin, "history/remove", new { key }));

        Assert.Equal(HttpStatusCode.BadRequest, await Post(admin, "pause", new { scope = "checks", minutes = 45 }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(admin, "pause", new { scope = "other", minutes = 30 }));
        Assert.Equal(HttpStatusCode.NotFound, await Post(admin, "pause", new { scope = "node", hostname = "NODE-X", minutes = 30 }));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "pause", new { scope = "node", hostname = "NODE-A", minutes = 30, note = "Updates" }));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "resume", new { scope = "node", hostname = "NODE-A" }));
        Assert.Equal(HttpStatusCode.NotFound, await Post(admin, "resume", new { scope = "node", hostname = "NODE-A" }));
    }
}
