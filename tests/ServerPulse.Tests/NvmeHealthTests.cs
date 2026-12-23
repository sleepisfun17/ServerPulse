extern alias AgentApp;
using System.Buffers.Binary;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class NvmeHealthTests
{
    private static byte[] Log(ushort kelvin, byte used, ulong hours)
    {
        var log = new byte[NvmeHealth.LogLength];
        BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1), kelvin);
        log[3] = 100;
        log[5] = used;
        BinaryPrimitives.WriteUInt64LittleEndian(log.AsSpan(128), hours);
        return log;
    }

    [Fact]
    public void ReadsTemperatureWearAndHours() =>
        Assert.Equal(new NvmeHealthLog(39, 5, 10718), NvmeHealth.Parse(Log(312, 5, 10718)));

    [Fact]
    public void ANewDriveReportsZeroWearInsteadOfUnknown() => Assert.Equal(0, NvmeHealth.Parse(Log(300, 0, 12))!.WearPercent);

    [Fact]
    public void WearPastTheRatedLifeStaysAValidPercentage() => Assert.Equal(100, NvmeHealth.Parse(Log(300, 140, 12))!.WearPercent);

    [Fact]
    public void ImpossibleReadingsAreUnknown() =>
        Assert.Equal(new NvmeHealthLog(null, 1, null), NvmeHealth.Parse(Log(0, 1, ulong.MaxValue)));

    [Fact]
    public void AnEmptyOrShortPageIsNoAnswer()
    {
        Assert.Null(NvmeHealth.Parse(new byte[NvmeHealth.LogLength]));
        Assert.Null(NvmeHealth.Parse(new byte[16]));
        Assert.Null(NvmeHealth.Read("not a number"));
    }
}
