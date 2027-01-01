extern alias AgentApp;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class ComputerIdentityTests
{
    [Theory]
    [InlineData("OFFICE-SERVER-0", "OFFICE-SERVER-01", "OFFICE-SERVER-01")]
    [InlineData("OFFICE-SERVER-0", "office-server-01.lan.example", "OFFICE-SERVER-01")]
    [InlineData("NODE-A", "node-a", null)]
    [InlineData("NODE-A", "", null)]
    [InlineData("NODE-A", null, null)]
    [InlineData("NODE-A", "has space", null)]
    public void FullNameOnlyAppearsWhenItAddsSomething(string machineName, string? dnsName, string? expected) =>
        Assert.Equal(expected, ComputerIdentity.Choose(machineName, dnsName));
}