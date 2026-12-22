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

    [Fact]
    public void MemoryRaisesAndClearsWithItsOwnThresholds()
    {
        List<AlertTransition> Memory(int after, double value) => Send(after, TestData.Sample(memory: value));

        Assert.Empty(Memory(0, 91));
        Assert.Empty(Memory(59, 91));
        var raised = Assert.Single(Memory(1, 91));
        Assert.Equal(("raised", "highMemory"), (raised.Action, raised.Alert.Type));
        Assert.Empty(Memory(60, 86));
        Assert.Empty(Memory(1, 85));
        Assert.Equal("recovered", Assert.Single(Memory(30, 85)).Action);
    }

    [Fact]
    public void RemovedDrivesAndServicesRecover()
    {
        var failing = TestData.Sample(disks: [TestData.Disk("C:", 90), TestData.Disk("D:", 90)],
            services: [new("svc", "Stopped")]);
        Send(0, failing);
        Send(5, failing);

        // A failed drive collection says nothing about which drives still exist.
        Assert.Empty(Send(5, TestData.Sample(disks: null, services: [new("SVC", "Stopped")])));

        var transitions = Send(5, TestData.Sample(disks: [TestData.Disk("c:", 90)]));
        Assert.All(transitions, transition => Assert.Equal("recovered", transition.Action));
        Assert.Equal(["D:", "svc"], transitions.Select(transition => transition.Alert.Subject).Order());
        Assert.Equal("C:", Assert.Single(_alerts.Active).Subject);
    }

    private static MetricSample Drive(double? celsius = 40, string? health = "Healthy", double? wear = 1, string media = "HDD") =>
        TestData.Sample(schemaVersion: 3) with { PhysicalDisks = [new("0", "Disk", media, health, celsius, wear, null, null, null, 100)] };

    [Fact]
    public void DriveHealthAndWearRaiseAtOnceAndAMissingReadingChangesNothing()
    {
        var raised = Send(0, Drive(health: "Warning", wear: 90));
        Assert.Equal(["driveHealth", "driveWear"], raised.Select(transition => transition.Alert.Type));
        Assert.Equal("Disk #0", raised[0].Alert.Subject);
        Assert.Empty(Send(5, Drive(health: null, wear: null)));
        Assert.Empty(Send(5, TestData.Sample()));
        Assert.Equal(2, Send(5, Drive()).Count(transition => transition.Action == "recovered"));
    }

    [Fact]
    public void ADriveMustStayHotAndItsLimitFollowsTheMedia()
    {
        Assert.Empty(Send(0, Drive(celsius: 60, media: "SSD")));
        Assert.Empty(Send(600, Drive(celsius: 60, media: "SSD")));
        Assert.Empty(Send(5, Drive(celsius: 56)));
        Assert.Empty(Send(599, Drive(celsius: 56)));
        Assert.Equal("driveTemperature", Assert.Single(Send(1, Drive(celsius: 56))).Alert.Type);
        Assert.Empty(Send(5, Drive(celsius: 51)));
        Assert.Empty(Send(5, Drive(celsius: null)));
        Assert.Empty(Send(5, Drive(celsius: 50)));
        Assert.Equal("recovered", Assert.Single(Send(60, Drive(celsius: 50))).Action);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "USB", true)]
    [InlineData(null, "NVMe", false)]
    [InlineData("SSD", "SATA", false)]
    public void ADriveOfUnknownTypeUsesTheHardDiskLimit(string? media, string? connection, bool alerts)
    {
        var sample = TestData.Sample(schemaVersion: 4) with
        { PhysicalDisks = [new("0", "Disk", media, "Healthy", 60, null, null, null, null, 100, connection)] };

        Assert.Empty(Send(0, sample));
        Assert.Equal(alerts, Send(600, sample).Any(transition => transition.Alert.Type == "driveTemperature"));
    }

    [Fact]
    public void ConfiguredThresholdsAreApplied()
    {
        var alerts = new NodeAlerts("NODE-A", _clock, new AlertOptions
        {
            Cpu = new() { RaisePercent = 50, ClearPercent = 40, RaiseAfterSeconds = 0, ClearAfterSeconds = 0 },
            Drive = new() { RaisePercent = 60, ClearPercent = 55 },
            ServiceStoppedReadings = 3
        });
        var sample = TestData.Sample(cpu: 51, disks: [TestData.Disk("C:", 61)], services: [new("svc", "Stopped")]);
        List<AlertTransition> transitions = [];
        void Deliver(int second) => alerts.OnSample(sample with { SampledAtUtc = TestData.Start.AddSeconds(second) },
            true, _clock.GetTimestamp(), TestData.Start, transitions);

        Deliver(1);
        Deliver(2);
        Assert.Equal(["highCpu", "driveCapacity"], transitions.Select(transition => transition.Alert.Type));
        Deliver(3);
        Assert.Equal("serviceStopped", transitions[^1].Alert.Type);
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
