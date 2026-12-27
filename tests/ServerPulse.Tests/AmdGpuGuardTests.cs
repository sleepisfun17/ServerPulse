extern alias AgentApp;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class AmdGpuGuardTests
{
    /// <summary>Fails after a LibreHardwareMonitor update that changes its internals: AMD sensors would then be left out.</summary>
    [Fact]
    public void Matches_the_library() => Assert.True(AmdGpuGuard.Fits);
}
