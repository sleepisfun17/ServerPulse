using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class AlertCenterTests : IDisposable
{
    private const string FullDrive = "NODE-A/driveCapacity/C:";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("serverpulse-alerts-");
    private readonly FakeTimeProvider _clock = new(TestData.Start);
    private readonly Recorder _sent = new();

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class Recorder : IAlertNotifier
    {
        public List<string> Actions { get; } = [];
        public void Enqueue(AlertTransition transition) => Actions.Add($"{transition.Action} {transition.Alert.Type}");
    }

    private string FilePath => Path.Combine(_directory.FullName, "alerts.json");

    // A new store on the same file is what a Hub restart looks like.
    private NodeStore Start() => new(new Dictionary<string, string> { ["NODE-A"] = "General" }, _clock, NullLogger<NodeStore>.Instance,
        notifier: _sent, alertCenter: new AlertCenter(FilePath, NullLogger.Instance));

    private void Send(NodeStore store, double used)
    {
        _clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(store.Ingest(TestData.Sample(sampledAt: _clock.GetUtcNow(), disks: [TestData.Disk("C:", used)])));
    }

    private static AlertState State(NodeStore store)
    {
        var subscription = store.Subscribe()!;
        store.Unsubscribe(subscription);
        return subscription.Snapshot.Alerts!;
    }

    [Fact]
    public void ARestartNeitherForgetsNorRepeatsAnAlert()
    {
        var store = Start();
        Send(store, 90);
        var started = Assert.Single(State(store).Active).StartedAtUtc;

        var restarted = Start();
        Assert.Equal(started, Assert.Single(State(restarted).Active).StartedAtUtc);
        Send(restarted, 90);
        Assert.Equal(["raised driveCapacity"], _sent.Actions);

        Send(restarted, 50);
        Assert.Equal(["raised driveCapacity", "recovered driveCapacity"], _sent.Actions);
        var finished = Assert.Single(State(Start()).History);
        Assert.Equal((started, _clock.GetUtcNow()), (finished.StartedAtUtc, finished.EndedAtUtc));
    }

    [Fact]
    public void AMuteUntilClearedEndsWithTheAlert()
    {
        var store = Start();
        Assert.False(store.MuteAlert(FullDrive, null));
        Send(store, 90);
        Assert.True(store.MuteAlert(FullDrive, null));
        Send(store, 50);
        Assert.Equal(["raised driveCapacity"], _sent.Actions);
        Assert.Empty(State(store).Muted);
        Assert.Single(State(store).History);

        Send(store, 90);
        Assert.Equal(["raised driveCapacity", "raised driveCapacity"], _sent.Actions);
    }

    [Fact]
    public void ATimedMuteCoversRepeatsAndRestartsAndThenReportsWhatIsStillWrong()
    {
        var store = Start();
        Send(store, 90);
        Assert.True(store.MuteAlert(FullDrive, TimeSpan.FromDays(1)));
        Send(store, 50);
        store = Start();
        Send(store, 90);
        Assert.Single(State(store).Muted);
        Assert.Equal(["raised driveCapacity"], _sent.Actions);

        _clock.Advance(TimeSpan.FromDays(1));
        Send(store, 90);
        store.Sweep(heartbeat: false);
        store.Sweep(heartbeat: false);
        Assert.Empty(State(store).Muted);
        Assert.Equal(2, _sent.Actions.Count(action => action == "raised driveCapacity"));
    }

    [Fact]
    public void AComputerThatMayBeOffRaisesNoOfflineAlertAndDropsAnActiveOne()
    {
        var store = Start();
        Send(store, 50);
        _clock.Advance(TimeSpan.FromMinutes(3));
        store.Sweep(heartbeat: false);
        Assert.Single(State(store).Active);

        store.SetAlertThresholds("node-a", new AlertThresholds(null, null, null, OfflineAlert: false));
        Assert.Empty(State(store).Active);
        store.Sweep(heartbeat: false);
        Assert.Empty(State(store).Active);
        Assert.Equal("OFFLINE", store.GetNodes()[0].Status);
        Assert.Equal(["raised nodeOffline"], _sent.Actions);

        store.SetAlertThresholds("NODE-A", null);
        store.Sweep(heartbeat: false);
        Assert.Single(State(store).Active);
    }

    [Fact]
    public void ARemovedComputerTakesItsAlertsAlong()
    {
        var store = Start();
        Send(store, 90);
        store.MuteAlert(FullDrive, TimeSpan.FromDays(7));
        store.RemoveNode("NODE-A");
        Assert.Empty(State(store).Active);
        Assert.Empty(State(Start()).Muted);
    }

    [Fact]
    public void NetworkChecksShareTheListAndRemovedTargetsLeaveIt()
    {
        var store = Start();
        store.Publish(new AlertTransition("raised", new ActiveAlert("ping/1", "Router", AlertCenter.PingType, "192.168.1.1", _clock.GetUtcNow()), _clock.GetUtcNow()));
        store.DropUnwatchedAlerts(["ping/1"]);
        Assert.Equal("Router", Assert.Single(State(store).Active).Hostname);
        store.DropUnwatchedAlerts([]);
        Assert.Empty(State(store).Active);
    }

    [Fact]
    public async Task AnOutageOfANetworkCheckIsNotReportedAgainAfterARestart()
    {
        var targets = new PingTargets(null);
        targets.Add("Nothing", "10.255.255.253", out var target);
        for (var start = 0; start < 2; start++)
        {
            var center = new AlertCenter(FilePath, NullLogger.Instance);
            var store = new NodeStore(new Dictionary<string, string>(), _clock, NullLogger<NodeStore>.Instance, notifier: _sent, alertCenter: center);
            var worker = new PingWorker(targets, new PingOptions(), _clock, new StoreAlertNotifier(store), NullLogger<PingWorker>.Instance, alerts: center)
            { Rounds = 1, TimeoutMilliseconds = 100 };
            for (var check = 0; check < 3; check++)
                await worker.CheckAllAsync(CancellationToken.None);
            Assert.Single(State(store).Active);
        }
        Assert.Equal(["raised pingDown"], _sent.Actions);
    }

    [Fact]
    public void WaitingAlertsAreLimitedAndADamagedFileDoesNotStopTheHub()
    {
        var store = Start();
        for (var index = 0; index < AlertCenter.MaxWaiting + 5; index++)
        {
            Send(store, 90);
            Send(store, 50);
        }
        Assert.Equal(AlertCenter.RecentCount, State(store).History.Length);
        using (var saved = JsonDocument.Parse(File.ReadAllText(FilePath)))
            Assert.Equal(AlertCenter.MaxWaiting, saved.RootElement.GetProperty("history").GetArrayLength());
        foreach (var damaged in new[] { "{ not json", "{\"active\":[{}]}" })
        {
            File.WriteAllText(FilePath, damaged);
            Assert.Empty(State(Start()).Active);
        }
    }

    [Fact]
    public async Task OnlyAdministratorsCanMute()
    {
        using var factory = new HubFactory();
        using var admin = factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        factory.Services.GetRequiredService<NodeStore>().Ingest(TestData.Sample(sampledAt: DateTimeOffset.UtcNow, disks: [TestData.Disk("C:", 90)]));
        using var anonymous = factory.CookieClient();

        async Task<HttpStatusCode> Post(HttpClient client, string action, object body)
        {
            using var response = await client.SendJsonAsync(HttpMethod.Post, $"/api/admin/alerts/{action}", body);
            return response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Post(anonymous, "mute", new { id = FullDrive }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(admin, "mute", new { id = FullDrive, hours = 5 }));
        Assert.Equal(HttpStatusCode.NotFound, await Post(admin, "mute", new { id = "NODE-A/highCpu/" }));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "mute", new { id = FullDrive, hours = 24 }));
        Assert.True(File.Exists(Path.Combine(factory.DataDirectory, "alerts.json")));
        Assert.Equal(HttpStatusCode.NoContent, await Post(admin, "unmute", new { id = FullDrive }));
        Assert.Equal(HttpStatusCode.NotFound, await Post(admin, "unmute", new { id = FullDrive }));

        using var put = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NODE-A/alerts", new { offlineAlert = false });
        Assert.Equal(HttpStatusCode.NoContent, put.StatusCode);
        var manage = JsonDocument.Parse(await admin.GetStringAsync("/api/admin/manage")).RootElement;
        Assert.False(manage.GetProperty("machines")[0].GetProperty("alerts").GetProperty("offlineAlert").GetBoolean());
    }
}
