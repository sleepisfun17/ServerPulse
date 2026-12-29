using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class ConnectTests : IDisposable
{
    private const string Router = "192.168.17.1";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("serverpulse-connect-");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 24, 5, 22, 0, TimeSpan.Zero));
    private readonly FakeConnector _network = new();
    private readonly Recorder _sent = new();
    private readonly ConnectTargets _targets = new(null);
    private bool _routerAnswers = true;
    private bool _internetAnswers = true;
    private bool _pinging = true;
    private double _routerLoss;
    private double _internetLoss;

    public void Dispose() => _folder.Delete(recursive: true);

    private sealed class FakeConnector : IConnector
    {
        public Dictionary<string, string?> Failures { get; } = [];
        public HashSet<string> Slow { get; } = [];
        public TaskCompletionSource<ConnectResult>? HangingGoogle { get; set; }
        public List<string> Attempts { get; } = [];

        public Task<ConnectResult> ConnectAsync(IPEndPoint address, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var name = address.ToString();
            Attempts.Add(name);
            if (name.StartsWith("8.8.8.8", StringComparison.Ordinal) && HangingGoogle is { } hanging)
                return hanging.Task;
            return Task.FromResult(Failures.GetValueOrDefault(name) is { } failure ? new ConnectResult(null, failure) : new ConnectResult(Slow.Contains(name) ? 1027 : 15, null));
        }
    }

    private sealed class Recorder : INetworkAlertNotifier
    {
        public List<AlertTransition> Sent { get; } = [];
        public List<ActiveAlert> Updates { get; } = [];
        public void Enqueue(AlertTransition transition) => Sent.Add(transition);
        public void Update(ActiveAlert alert) => Updates.Add(alert);
    }

    private const string Cloudflare = "1.1.1.1:443";
    private const string Google = "8.8.8.8:443";

    private ConnectWorker Create(ConnectOptions? options = null, HistoryStore? history = null, INetworkAlertNotifier? notifier = null, AlertCenter? alerts = null) =>
        new(_targets, options ?? new ConnectOptions(), _network, _clock, notifier ?? _sent, NullLogger<ConnectWorker>.Instance,
            Pings, history, alerts, () => [IPAddress.Parse(Router)]);

    private IReadOnlyList<PingState> Pings()
    {
        return _pinging ? [State(Router, _routerAnswers, _routerLoss), State("1.1.1.1", _internetAnswers, _internetLoss), State("8.8.8.8", _internetAnswers, _internetLoss)] : [];

        PingState State(string address, bool answers, double loss) => new(address, address, address, answers, null, null, null, null,
            [new PingPoint(_clock.GetUtcNow().ToUnixTimeSeconds() - 1, answers ? 15 : null, answers ? loss : 100)]);
    }

    /// <summary>One interval in which every target is tried once. "x" fails both, "c" and "g" only Cloudflare or Google, "." nothing; "S", "C" and "G" are slow instead.</summary>
    private async Task Run(ConnectWorker worker, string pattern, string reason = ConnectFailure.Timeout)
    {
        foreach (var step in pattern)
        {
            _network.Failures[Cloudflare] = step is 'x' or 'c' ? reason : null;
            _network.Failures[Google] = step is 'x' or 'g' ? reason : null;
            _network.Slow.Clear();
            if (step is 'S' or 'C')
                _network.Slow.Add(Cloudflare);
            if (step is 'S' or 'G')
                _network.Slow.Add(Google);
            // The targets take turns within the interval.
            for (var second = 0; second < 15; second++)
            {
                await Task.WhenAll(worker.StartDue(CancellationToken.None));
                _clock.Advance(TimeSpan.FromSeconds(1));
            }
        }
    }

    [Fact]
    public async Task EveryAttemptOpensANewConnectionAndClosesIt()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connector = new TcpConnector(NullLogger<TcpConnector>.Instance);
        var ports = new HashSet<int>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var accepted = listener.AcceptSocketAsync();
            var result = await connector.ConnectAsync((IPEndPoint)listener.LocalEndpoint, TimeSpan.FromSeconds(3), CancellationToken.None);
            Assert.Null(result.Failure);
            Assert.InRange(result.Ms!.Value, 0, 3000);
            using var socket = await accepted.WaitAsync(TimeSpan.FromSeconds(5));
            ports.Add(((IPEndPoint)socket.RemoteEndPoint!).Port);
            // Zero bytes means the other side closed, without having sent anything.
            Assert.Equal(0, await socket.ReceiveAsync(new byte[1]).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Equal(5, ports.Count);
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task AClosedPortIsRefused()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = (IPEndPoint)listener.LocalEndpoint;
        listener.Stop();
        // Windows repeats a refused connection for about two seconds before it gives up.
        var result = await new TcpConnector(NullLogger<TcpConnector>.Instance).ConnectAsync(address, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(new ConnectResult(null, ConnectFailure.Refused), result);
    }

    [Fact]
    public async Task AnAttemptWithoutAnAnswerTimesOutButAStoppingHubIsNotAFailure()
    {
        // A closed port keeps Windows busy long enough to hit a short limit without leaving this computer.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = (IPEndPoint)listener.LocalEndpoint;
        listener.Stop();
        var connector = new TcpConnector(NullLogger<TcpConnector>.Instance);
        Assert.Equal(new ConnectResult(null, ConnectFailure.Timeout), await connector.ConnectAsync(address, TimeSpan.FromMilliseconds(100), CancellationToken.None));
        using var stopping = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connector.ConnectAsync(address, TimeSpan.FromSeconds(10), stopping.Token));
    }

    [Theory]
    [InlineData(10060, ConnectFailure.Timeout)]
    [InlineData(10061, ConnectFailure.Refused)]
    [InlineData(10051, ConnectFailure.Unreachable)]
    [InlineData(10065, ConnectFailure.Unreachable)]
    [InlineData(10048, ConnectFailure.LocalPorts)]
    [InlineData(10055, ConnectFailure.LocalPorts)]
    [InlineData(10013, ConnectFailure.Other)]
    public void WindowsErrorsKeepTheirReason(int code, string reason) =>
        Assert.Equal(reason, ConnectFailure.From(new SocketException(code).SocketErrorCode));

    [Fact]
    public async Task IntermittentFailuresRaiseOneAlertAndTenSuccessesInARowClearIt()
    {
        var worker = Create();
        await Run(worker, "c..c...");
        Assert.Empty(_sent.Sent);
        await Run(worker, "c");
        var raised = Assert.Single(_sent.Sent);
        Assert.Equal(("raised", AlertCenter.ConnectType, "connect/cloudflare", Cloudflare), (raised.Action, raised.Alert.Type, raised.Alert.Id, raised.Alert.Subject));

        // Nine successes and another failure start the count again.
        await Run(worker, ".........c.........");
        Assert.Single(_sent.Sent);
        Assert.True(worker.States()[0].Failing);
        await Run(worker, ".");
        Assert.Equal(["raised", "recovered"], _sent.Sent.Select(transition => transition.Action));
        Assert.Equal(raised.Alert with { Value = null }, _sent.Sent[1].Alert with { Value = null });
        // Four of the 18 attempts up to the last failure; the ten good ones after it do not count.
        Assert.Equal(22.2, _sent.Sent[1].Alert.Value);
        Assert.False(worker.States()[0].Failing);
    }

    [Fact]
    public async Task FailuresSpreadWiderThanTheWindowRaiseOnlyTheAlertForOccasionalDrops()
    {
        await Run(Create(), "x....x....x....x....x");
        Assert.Equal(AlertCenter.OccasionalType, Assert.Single(_sent.Sent).Alert.Type);
    }

    [Fact]
    public async Task FailuresInAPauseAreNotOccasionalDropsAfterIt()
    {
        var center = new AlertCenter(null, NullLogger.Instance);
        var worker = Create(alerts: center);
        await Run(worker, Quiet(30));
        center.Pause(new AlertPause(AlertPause.Checks, null, _clock.GetUtcNow().AddMinutes(30)));
        await Run(worker, RealDrops);
        center.EndPauses(_ => true);
        await Run(worker, "c" + Quiet(5));
        Assert.Empty(_sent.Sent);
        // The panel still shows what happened.
        Assert.Equal(3, worker.States()[0].Recent.Failed);
    }

    private static string Quiet(int minutes) => new('.', minutes * 4);

    // The spacing of a real case: about 4 % failed and 5 % slow, never three failures close together, and no ping lost.
    private const string RealDrops = "..C..g..G......g....c....C.C...c...";

    [Fact]
    public async Task OccasionalDropsRaiseOneAlertForTheWholeLineAndHalfAnHourWithoutThemClearsIt()
    {
        var worker = Create();
        await Run(worker, Quiet(30) + RealDrops);
        var raised = Assert.Single(_sent.Sent);
        Assert.Equal(("raised", ConnectWorker.OccasionalId, AlertCenter.OccasionalType, ConnectCause.OnlyNew),
            (raised.Action, raised.Alert.Id, raised.Alert.Type, raised.Alert.Cause));
        Assert.Equal($"{Cloudflare}, {Google}", raised.Alert.Subject);
        // It starts with the first drop, not with the moment there were enough of them.
        Assert.InRange((raised.OccurredAtUtc - raised.Alert.StartedAtUtc).TotalMinutes, 5, 9);
        Assert.True(AlertCenter.IsNetworkCheck(raised.Alert.Type));
        Assert.All(worker.States(), state => Assert.True(state is { Occasional: true, Failing: false }));
        Assert.Equal((30, 2, 3), (worker.States()[0].Recent.Minutes, worker.States()[0].Recent.Failed, worker.States()[0].Recent.Slow));

        await Run(worker, Quiet(25) + "c" + Quiet(28));
        Assert.Single(_sent.Sent);
        await Run(worker, Quiet(3));
        Assert.Equal(["raised", "recovered"], _sent.Sent.Select(transition => transition.Action));
        Assert.All(worker.States(), state => Assert.False(state.Occasional));
        Assert.Equal(0, worker.States()[0].Recent.Failed + worker.States()[0].Recent.Slow);
    }

    [Theory]
    [InlineData("x")]
    [InlineData("SSSSSSSSSSSS")]
    public async Task AFewDropsAnHourOrAShortDisturbanceRaiseNothing(string disturbance)
    {
        await Run(Create(), string.Concat(Enumerable.Repeat(disturbance + Quiet(35), 4)));
        Assert.Empty(_sent.Sent);
    }

    [Fact]
    public async Task AnOutageIsNotAnOccasionalDropAsWell()
    {
        await Run(Create(), Quiet(10) + new string('x', 60) + Quiet(35));
        Assert.Equal(4, _sent.Sent.Count);
        Assert.All(_sent.Sent, transition => Assert.Equal(AlertCenter.ConnectType, transition.Alert.Type));
    }

    [Fact]
    public async Task ATargetThatStaysDownDoesNotKeepTheAlertAlive()
    {
        var worker = Create();
        await Run(worker, Quiet(30) + RealDrops);
        await Run(worker, new string('g', 31 * 4));
        Assert.Equal([ConnectWorker.OccasionalId, "connect/google", ConnectWorker.OccasionalId], _sent.Sent.Select(transition => transition.Alert.Id));
        Assert.Equal("recovered", _sent.Sent[^1].Action);
    }

    [Theory]
    [InlineData(0, 0, "S", ConnectFailure.Timeout, ConnectCause.OnlyNew)]
    [InlineData(5, 5, "S", ConnectFailure.Timeout, ConnectCause.LocalLoss)]
    [InlineData(0, 5, "S", ConnectFailure.Timeout, ConnectCause.InternetLoss)]
    [InlineData(0, 0, "G", ConnectFailure.Timeout, ConnectCause.OneTarget)]
    [InlineData(0, 0, "x", ConnectFailure.LocalPorts, ConnectCause.LocalPorts)]
    public async Task OccasionalDropsAreComparedWithTheLossOfThePings(double routerLoss, double internetLoss, string who, string reason, string cause)
    {
        (_routerLoss, _internetLoss) = (routerLoss, internetLoss);
        await Run(Create(), string.Concat(Enumerable.Repeat(who + "....", 6)), reason);
        Assert.Equal(cause, Assert.Single(_sent.Sent).Alert.Cause);
    }

    [Fact]
    public async Task OnlyInternetTargetsCountAsOccasionalDrops()
    {
        foreach (var target in _targets.All)
            _targets.Remove(target.Id);
        Assert.Null(_targets.Add("NAS", "192.168.1.5:445", out _));
        _network.Failures["192.168.1.5:445"] = null;
        var worker = Create();
        for (var round = 0; round < 6; round++)
        {
            _network.Slow.Add("192.168.1.5:445");
            for (var second = 0; second < 90; second++)
            {
                await Task.WhenAll(worker.StartDue(CancellationToken.None));
                _clock.Advance(TimeSpan.FromSeconds(1));
            }
        }
        Assert.Empty(_sent.Sent);
        Assert.True(worker.States()[0].Recent.Slow > 10);
        Assert.DoesNotContain(ConnectWorker.OccasionalId, AdminApi.CheckAlertIds(null, _targets));
    }

    [Fact]
    public async Task TheAlertForOccasionalDropsSurvivesARestartAndEndsWhenItIsTurnedOff()
    {
        var path = Path.Combine(_folder.FullName, "alerts.json");
        (AlertCenter Center, ConnectWorker Worker) Start(ConnectOptions options)
        {
            var center = new AlertCenter(path, NullLogger.Instance);
            var store = new NodeStore(new Dictionary<string, string>(), _clock, NullLogger<NodeStore>.Instance, notifier: _sent, alertCenter: center);
            store.DropUnwatchedAlerts(AdminApi.CheckAlertIds(null, _targets));
            return (center, Create(options, notifier: new StoreAlertNotifier(store), alerts: center));
        }

        await Run(Start(new ConnectOptions()).Worker, Quiet(30) + RealDrops);
        var restarted = Start(new ConnectOptions());
        await Run(restarted.Worker, Quiet(20));
        // Too early to say that it is over: the Hub has only looked for 20 minutes.
        Assert.Equal(ConnectWorker.OccasionalId, Assert.Single(restarted.Center.State.Active).Id);
        Assert.Single(_sent.Sent);

        var off = Start(new ConnectOptions { OccasionalPercent = 0 });
        await Run(off.Worker, "." + RealDrops);
        Assert.Empty(off.Center.State.Active);
        Assert.Equal(["raised", "recovered"], _sent.Sent.Select(transition => transition.Action));
    }

    [Fact]
    public async Task TheThresholdsCanBeChangedAndOldFailuresDoNotRaiseAgain()
    {
        var worker = Create(new ConnectOptions { WindowAttempts = 5, RaiseFailures = 2, ClearSuccesses = 2 });
        await Run(worker, "c.c..");
        Assert.Equal(["raised", "recovered"], _sent.Sent.Select(transition => transition.Action));
        await Run(worker, "c");
        Assert.Equal(2, _sent.Sent.Count);

        foreach (var invalid in new[]
        {
            new ConnectOptions { TimeoutSeconds = 15 }, new ConnectOptions { IntervalSeconds = 1 },
            new ConnectOptions { RaiseFailures = 11 }, new ConnectOptions { ClearSuccesses = 0 },
            new ConnectOptions { OccasionalPercent = -1 }, new ConnectOptions { OccasionalPercent = double.NaN },
            new ConnectOptions { OccasionalMinutes = 61 }, new ConnectOptions { SlowMilliseconds = 0 }
        })
            Assert.Throws<InvalidOperationException>(invalid.Validate);
        new ConnectOptions().Validate();
    }

    [Theory]
    [InlineData(false, false, "x", ConnectFailure.Timeout, ConnectCause.LocalNetwork)]
    [InlineData(true, false, "x", ConnectFailure.Unreachable, ConnectCause.InternetDown)]
    [InlineData(true, true, "x", ConnectFailure.Timeout, ConnectCause.NewConnections)]
    [InlineData(true, true, "c", ConnectFailure.Refused, ConnectCause.OneTarget)]
    [InlineData(true, true, "x", ConnectFailure.LocalPorts, ConnectCause.LocalPorts)]
    public async Task TheAlertSaysWhatKindOfDropItLooksLike(bool router, bool internet, string who, string reason, string cause)
    {
        (_routerAnswers, _internetAnswers) = (router, internet);
        await Run(Create(), $"{who}.{who}.{who}", reason);
        Assert.Equal(who == "x" ? 2 : 1, _sent.Sent.Count);
        Assert.All(_sent.Sent, transition => Assert.Equal(cause, transition.Alert.Cause));
    }

    [Fact]
    public async Task WithoutPingsTheCauseStaysUnclear()
    {
        _pinging = false;
        await Run(Create(), "xxx");
        Assert.All(_sent.Sent, transition => Assert.Equal(ConnectCause.Unknown, transition.Alert.Cause));
    }

    [Fact]
    public async Task ATargetOnThisNetworkDoesNotHideAnInternetProblem()
    {
        Assert.Null(_targets.Add("NAS", "192.168.17.5:445", out _));
        await Run(Create(), "xxx");
        Assert.Equal(2, _sent.Sent.Count);
        Assert.All(_sent.Sent, transition => Assert.Equal(ConnectCause.NewConnections, transition.Alert.Cause));
    }

    [Fact]
    public async Task TheCauseIsRefinedWithoutNotifyingAgain()
    {
        var worker = Create();
        await Run(worker, "ccc");
        Assert.Equal(ConnectCause.OneTarget, Assert.Single(_sent.Sent).Alert.Cause);
        await Run(worker, "xxx");
        var updated = Assert.Single(_sent.Updates);
        Assert.Equal(("connect/cloudflare", ConnectCause.NewConnections), (updated.Id, updated.Cause));
        // One alert per target, each reported once. The clear cause is kept when only this target still fails.
        Assert.Equal(["connect/cloudflare", "connect/google"], _sent.Sent.Select(transition => transition.Alert.Id));
        await Run(worker, "..........cc");
        Assert.Single(_sent.Updates);
    }

    [Fact]
    public async Task ASlowTargetDelaysNoOther()
    {
        var hanging = _network.HangingGoogle = new TaskCompletionSource<ConnectResult>();
        var worker = Create();
        for (var second = 0; second < 60; second++)
        {
            _ = worker.StartDue(CancellationToken.None);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(4, _network.Attempts.Count(address => address == Cloudflare));
        Assert.Equal(1, _network.Attempts.Count(address => address == Google));
        Assert.True(worker.States()[0].Up);
        Assert.Null(worker.States()[1].Up);

        hanging.SetResult(new ConnectResult(null, ConnectFailure.Timeout));
        await Task.WhenAll(worker.StartDue(CancellationToken.None));
        Assert.Equal(2, _network.Attempts.Count(address => address == Google));
    }

    [Fact]
    public async Task AlertsUseTheSharedListAndSurviveARestart()
    {
        var path = Path.Combine(_folder.FullName, "alerts.json");
        for (var start = 0; start < 2; start++)
        {
            var center = new AlertCenter(path, NullLogger.Instance);
            var store = new NodeStore(new Dictionary<string, string>(), _clock, NullLogger<NodeStore>.Instance, notifier: _sent, alertCenter: center);
            store.DropUnwatchedAlerts(AdminApi.CheckAlertIds(null, _targets));
            var worker = Create(notifier: new StoreAlertNotifier(store), alerts: center);
            await Run(worker, "ccc");
            var active = Assert.Single(center.State.Active);
            Assert.Equal(ConnectCause.OneTarget, active.Cause);
            Assert.True(store.MuteAlert(active.Id, null));
            if (start == 0)
                continue;
            await Run(worker, "..........");
            Assert.Empty(center.State.Active);
            Assert.Empty(center.State.Muted);
            Assert.Equal(ConnectCause.OneTarget, Assert.Single(center.State.History).Cause);
        }
        // The recovery of a muted alert is not sent either.
        Assert.Equal("raised", Assert.Single(_sent.Sent).Action);
    }

    [Fact]
    public async Task AnExistingDatabaseAndPingFileStillLoadAndResultsJoinThem()
    {
        var database = Path.Combine(_folder.FullName, "serverpulse.db");
        var bucket = _clock.GetUtcNow().AddHours(-1).ToUnixTimeSeconds() / 60 * 60;
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE rollup (tier INTEGER NOT NULL, host TEXT NOT NULL, bucket INTEGER NOT NULL, key TEXT NOT NULL,
                    avg REAL NOT NULL, max REAL NOT NULL, n INTEGER NOT NULL, PRIMARY KEY (tier, host, bucket, key)) WITHOUT ROWID;
                INSERT INTO rollup VALUES (60, 'ping', {bucket}, 'ping:abcd1234:ms', 15, 16, 2), (60, 'ping', {bucket}, 'ping:abcd1234:loss', 0, 0, 2);
                """;
            command.ExecuteNonQuery();
        }
        var pingFile = Path.Combine(_folder.FullName, "ping-targets.json");
        const string saved = """{"version":1,"targets":[{"id":"abcd1234","name":"Router","address":"192.168.17.1"},{"id":"b","name":"CF","address":"1.1.1.1"}]}""";
        File.WriteAllText(pingFile, saved);

        using var history = new HistoryStore(database, new HistoryOptions(), _clock, NullLogger<HistoryStore>.Instance);
        Assert.True(history.Available);
        Assert.Equal(["Router", "CF"], new PingTargets(pingFile).All.Select(target => target.Name));

        // Four attempts in one minute, one of them failed.
        await Run(Create(history: history), "c...");
        history.Flush(everything: true);
        Assert.Equal(15, Assert.Single(history.Query("ping", "24h", ["ping:abcd1234:ms"])!.Series["ping:abcd1234:ms"])[1]);
        var series = history.Query(ConnectWorker.HistoryHost, "24h", ConnectWorker.HistoryKeys("cloudflare"))!.Series;
        Assert.Equal([25, 100], Assert.Single(series["connect:cloudflare:fail"])[1..]);
        Assert.Equal(15, Assert.Single(series["connect:cloudflare:ms"])[1]);
        Assert.Single(series["connect:cloudflare:timeout"]);
        Assert.Empty(series["connect:cloudflare:localPorts"]);
        Assert.Equal(saved, File.ReadAllText(pingFile));
    }

    [Fact]
    public void AlertsSavedByAnOlderHubStillLoad()
    {
        var path = Path.Combine(_folder.FullName, "alerts.json");
        File.WriteAllText(path, """{"active":[{"id":"ping/1","hostname":"Router","type":"pingDown","subject":"192.168.17.1","startedAtUtc":"2026-12-24T05:00:00Z"}],"muted":[],"history":[]}""");
        Assert.Null(Assert.Single(new AlertCenter(path, NullLogger.Instance).State.Active).Cause);
    }

    [Fact]
    public void TargetsNeedAnAllowedAddressWithAPort()
    {
        var path = Path.Combine(_folder.FullName, "connect-targets.json");
        var targets = new ConnectTargets(path);
        Assert.Equal([Cloudflare, Google], targets.All.Select(target => target.Address));
        Assert.False(File.Exists(path));
        foreach (var bad in new[] { "1.1.1.1", "one.one.one.one:443", "1.1.1.1:0", "1.1.1.1:70000", "93.184.216.34:443", "127.0.0.1:443", Cloudflare, "" })
            Assert.NotNull(targets.Add("Bad", bad, out _));
        Assert.Null(targets.Add("NAS", "192.168.1.5:445", out _));
        Assert.Null(targets.Add("Six", "[fd12::1]:443", out _));
        Assert.Equal(targets.All, new ConnectTargets(path).All);
        foreach (var target in targets.All)
            Assert.True(targets.Remove(target.Id));
        // Removing the defaults is a choice that a restart keeps.
        Assert.Empty(new ConnectTargets(path).All);
    }

    [Fact]
    public async Task AdministratorsManageTargetsAndViewersSeeThem()
    {
        using var factory = new HubFactory();
        using var admin = factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        using var setup = await admin.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        using var rejected = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/connect", new { name = "Web", address = "93.184.216.34:443" });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var added = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/connect", new { name = "NAS", address = "192.168.1.5:445" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var id = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var manage = await admin.GetFromJsonAsync<JsonElement>("/api/admin/manage");
        Assert.Equal(3, manage.GetProperty("connect").GetArrayLength());

        using var anonymous = factory.CookieClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync("/api/connect")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync($"/api/connect/{id}/history?range=24h")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.GetAsync($"/api/connect/{id}/history?range=1h")).StatusCode);
        using var forbidden = await anonymous.SendJsonAsync(HttpMethod.Delete, $"/api/admin/connect/{id}");
        Assert.Equal(HttpStatusCode.Unauthorized, forbidden.StatusCode);
        using var removed = await admin.SendJsonAsync(HttpMethod.Delete, $"/api/admin/connect/{id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/connect/{id}/history?range=24h")).StatusCode);
    }
}
