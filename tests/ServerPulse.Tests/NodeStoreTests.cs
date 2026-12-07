using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public class NodeStoreTests
{
    private readonly FakeTimeProvider _clock = new(TestData.Start);
    private readonly Dictionary<string, string> _roster = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NODE-A"] = "General"
    };

    private NodeStore CreateStore() => new(_roster, _clock, NullLogger<NodeStore>.Instance);

    private static ActiveAlert[] Alerts(NodeStore store)
    {
        var subscription = store.Subscribe()!;
        store.Unsubscribe(subscription);
        return subscription.Snapshot.ActiveAlerts;
    }

    [Fact]
    public void UnknownHostIsRejected()
    {
        var store = CreateStore();

        Assert.False(store.Ingest(TestData.Sample("STRANGER")));
        Assert.True(store.Ingest(TestData.Sample("node-a")));
    }

    [Fact]
    public void SweepReportsOfflineAfterFifteenSeconds()
    {
        var store = CreateStore();
        store.Ingest(TestData.Sample());

        _clock.Advance(TimeSpan.FromSeconds(15));
        store.Sweep(heartbeat: false);
        Assert.Equal("ONLINE", store.GetNodes()[0].Status);
        Assert.Empty(Alerts(store));

        _clock.Advance(TimeSpan.FromSeconds(1));
        store.Sweep(heartbeat: false);
        Assert.Equal("OFFLINE", store.GetNodes()[0].Status);
        Assert.Equal("nodeOffline", Assert.Single(Alerts(store)).Type);

        store.Ingest(TestData.Sample(sampledAt: _clock.GetUtcNow()));
        Assert.Empty(Alerts(store));
    }

    [Fact]
    public void NodeAwaitingFirstSampleGetsStartupGrace()
    {
        var store = CreateStore();

        _clock.Advance(TimeSpan.FromSeconds(59));
        store.Sweep(heartbeat: false);
        Assert.Empty(Alerts(store));

        _clock.Advance(TimeSpan.FromSeconds(1));
        store.Sweep(heartbeat: false);
        Assert.Equal("nodeOffline", Assert.Single(Alerts(store)).Type);
    }

    [Fact]
    public void ConfiguredOfflineAndGraceTimesAreApplied()
    {
        var store = new NodeStore(_roster, _clock, NullLogger<NodeStore>.Instance,
            new AlertOptions { OfflineAfterSeconds = 30, StartupGraceSeconds = 5 });

        _clock.Advance(TimeSpan.FromSeconds(5));
        store.Sweep(heartbeat: false);
        Assert.Equal("nodeOffline", Assert.Single(Alerts(store)).Type);

        store.Ingest(TestData.Sample());
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal("ONLINE", store.GetNodes()[0].Status);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("OFFLINE", store.GetNodes()[0].Status);
    }

    [Fact]
    public void SamplesAreDroppedAfterOneHour()
    {
        var store = CreateStore();
        store.Ingest(TestData.Sample());

        _clock.Advance(TimeSpan.FromHours(1));
        Assert.NotNull(store.GetNodes()[0].Latest);

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(store.GetNodes()[0].Latest);
    }

    [Fact]
    public void HourlyCheckpointSurvivesSerializationAndRestore()
    {
        var store = CreateStore();
        store.Ingest(TestData.Sample(cpu: 90, memory: 40));
        _clock.Advance(TimeSpan.FromSeconds(10));
        store.Ingest(TestData.Sample(cpu: 30, memory: 40, sampledAt: _clock.GetUtcNow()));

        var snapshot = store.CaptureHourlyCheckpoint(0)!;
        Assert.Null(store.CaptureHourlyCheckpoint(snapshot.Revision));
        var json = JsonSerializer.Serialize(snapshot.Checkpoint, HubJson.Context.HourlyCheckpoint);

        var restored = CreateStore();
        restored.RestoreHourlyCheckpoint(JsonSerializer.Deserialize(json, HubJson.Context.HourlyCheckpoint)!);

        var expected = Assert.Single(store.GetHourlyPeaks("NODE-A")!.Hours);
        var actual = Assert.Single(restored.GetHourlyPeaks("NODE-A")!.Hours);
        Assert.Equal(expected, actual);
        Assert.Equal(90, actual.CpuPeakPercent);
        Assert.Equal(10, actual.CpuObservedSeconds);
        Assert.Equal(10, actual.CpuAbove85Seconds);
    }
}
