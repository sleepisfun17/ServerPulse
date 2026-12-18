extern alias AgentApp;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public sealed class AgentUpdateTests
{
    private static readonly string Hash = new('a', 64);

    [Theory]
    [InlineData("3.0.1", true)]
    [InlineData("3.1.0", true)]
    [InlineData("3.0.0", false)]
    [InlineData("2.9.9", false)]
    [InlineData("nonsense", false)]
    public void OnlyNewerVersionsAreAccepted(string version, bool accepted) =>
        Assert.Equal(accepted, UpdateWorker.IsAcceptable(new UpdateOffer(version, Hash), new Version(3, 0, 0, 0)));

    [Fact]
    public void MalformedChecksumsAreRejected() =>
        Assert.False(UpdateWorker.IsAcceptable(new UpdateOffer("3.0.1", "xyz"), new Version(3, 0, 0, 0)));
}
