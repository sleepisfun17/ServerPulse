extern alias AgentApp;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class ComputerIdentityTests
{
    [Theory]
    [InlineData("MIRUKU-HP-SERVE", "MIRUKU-HP-SERVER", "MIRUKU-HP-SERVER")]
    [InlineData("MIRUKU-HP-SERVE", "miruku-hp-server.lan.example", "MIRUKU-HP-SERVER")]
    [InlineData("NODE-A", "node-a", null)]
    [InlineData("NODE-A", "", null)]
    [InlineData("NODE-A", null, null)]
    [InlineData("NODE-A", "has space", null)]
    public void FullNameOnlyAppearsWhenItAddsSomething(string machineName, string? dnsName, string? expected) =>
        Assert.Equal(expected, ComputerIdentity.Choose(machineName, dnsName));
}