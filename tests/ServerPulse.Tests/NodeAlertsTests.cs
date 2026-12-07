using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public class NodeAlertsTests
{
    private readonly FakeTimeProvider _clock = new(TestData.Start);
    private readonly NodeAlerts _alerts;

    public NodeAlertsTests() => _alerts = new NodeAlerts("NODE-A", _clock);

    // Advances the clock, then delivers one sample with a fresh sample timestamp.
    private List<AlertTransition> Send(int afterSeconds, MetricSample sample, bool continuous = true)
    {
        _clock.Advance(TimeSpan.FromSeconds(afterSeconds));
        var utc = _clock.GetUtcNow();
        List<AlertTransition> transitions = [];
        _alerts.OnSample(sample with { SampledAtUtc = utc }, continuous, _clock.GetTimestamp(), utc, transitions);
        return transitions;
    }

    private List<AlertTransition> Cpu(int afterSeconds, double value, bool continuous = true) =>
        Send(afterSeconds, TestData.Sample(cpu: value), continuous);

    [Fact]
    public void CpuRaisesAfterSixtySecondsAndClearsAfterThirty()
    {
        Assert.Empty(Cpu(0, 90));
        Assert.Empty(Cpu(59, 90));
        var raised = Assert.Single(Cpu(1, 90));
        Assert.Equal(("raised", "highCpu"), (raised.Action, raised.Alert.Type));

        // Between the clear and raise levels neither direction progresses.
        Assert.Empty(Cpu(60, 83));
        Assert.Empty(Cpu(1, 80));
        Assert.Empty(Cpu(29, 80));
        Assert.Equal("recovered", Assert.Single(Cpu(1, 80)).Action);
    }

    [Fact]
    public void CpuDipResetsTheTimer()
    {
        Cpu(0, 90);
        Cpu(50, 85);
        Assert.Empty(Cpu(5, 90));
        Assert.Empty(Cpu(55, 90));
        Assert.Single(Cpu(5, 90));
    }

    [Fact]
    public void ContinuityBreakResetsCpuAndServiceCandidates()
    {
        var stopped = TestData.Sample(cpu: 90, services: [new("svc", "Stopped")]);
        Send(0, stopped);

        Assert.Empty(Send(60, stopped, continuous: false));
        var transitions = Send(5, stopped);
        Assert.Equal("serviceStopped", Assert.Single(transitions).Alert.Type);
        Assert.Equal("highCpu", Assert.Single(Send(55, stopped)).Alert.Type);
    }

    [Fact]
    public void RepeatedSampleTimestampIsIgnored()
    {
        var sample = TestData.Sample(services: [new("svc", "Stopped")]);
        List<AlertTransition> transitions = [];

        _alerts.OnSample(sample, true, _clock.GetTimestamp(), TestData.Start, transitions);
        _alerts.OnSample(sample, true, _clock.GetTimestamp(), TestData.Start, transitions);

        Assert.Empty(transitions);
    }

    [Fact]
    public void DriveOpensAboveRaiseAndClearsAtClearLevel()
    {
        List<AlertTransition> Drive(double used) => Send(5, TestData.Sample(disks: [TestData.Disk("C:", used)]));

        Assert.Empty(Drive(85));
        Assert.Equal("C:", Assert.Single(Drive(86)).Alert.Subject);
        Assert.Empty(Drive(81));
        Assert.Equal("recovered", Assert.Single(Drive(80)).Action);
    }

    [Fact]
    public void ServiceNeedsTwoStoppedReadings()
    {
        var stopped = TestData.Sample(services: [new("svc", "Stopped")]);
        var running = TestData.Sample(services: [new("svc", "Running")]);

        Assert.Empty(Send(5, stopped));
        Assert.Empty(Send(5, running));
        Assert.Empty(Send(5, stopped));
        Assert.Equal("raised", Assert.Single(Send(5, stopped)).Action);
        Assert.Equal("recovered", Assert.Single(Send(5, running)).Action);
    }
}
