extern alias AgentApp;
using AgentApp::ServerPulse.Agent;

namespace ServerPulse.Tests;

public class AgentTests
{
    private static AgentSettings Settings(string url = "https://hub.example") => new() { HubUrl = url, ApiKey = "key" };

    [Theory]
    [InlineData("https://hub.example")]
    [InlineData("https://hub.example/")]
    [InlineData("http://127.0.0.1:5080")]
    [InlineData("http://localhost:5080")]
    public void AcceptedHubUrlsProduceEndpoints(string url)
    {
        var endpoints = Settings(url).ValidateAndGetHubEndpoints();

        Assert.EndsWith("/api/ingest", endpoints.IngestUrl.AbsolutePath);
        Assert.EndsWith("/api/agent/check", endpoints.CheckUrl.AbsolutePath);
    }

    [Fact]
    public void BasePathIsKept()
    {
        var endpoints = Settings("https://hub.example/pulse").ValidateAndGetHubEndpoints();

        Assert.Equal("https://hub.example/pulse/api/ingest", endpoints.IngestUrl.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://hub.example")]
    [InlineData("ftp://hub.example")]
    [InlineData("https://user@hub.example")]
    [InlineData("https://hub.example/?q=1")]
    [InlineData("https://hub.example/#x")]
    public void UnsafeHubUrlsAreRejected(string url) =>
        Assert.Throws<InvalidOperationException>(() => Settings(url).ValidateAndGetHubEndpoints());

    [Fact]
    public void OtherInvalidSettingsAreRejected()
    {
        Action<AgentSettings>[] changes =
        [
            s => s.ApiKey = "has space",
            s => s.NodeRole = "",
            s => s.SampleIntervalSeconds = 0,
            s => s.SampleIntervalSeconds = 15,
            s => s.RoleIntervalSeconds = 31,
            s => { s.EnableSqlMetrics = true; s.SqlInstanceName = "host\\instance"; },
            s => s.Services = [" "]
        ];

        foreach (var change in changes)
        {
            var settings = Settings();
            change(settings);
            Assert.Throws<InvalidOperationException>(() => settings.ValidateAndGetHubEndpoints());
        }
    }

    [Fact]
    public void InvocationSeparatesCheckArgumentsFromHostArguments()
    {
        var path = @"C:\config\appsettings.json";
        var invocation = AgentInvocation.Parse(["--check", "--check-config", path, "--Agent:NodeRole=Sql"]);

        Assert.True(invocation.CheckMode);
        Assert.Equal(path, invocation.ConfigFile);
        Assert.Equal(["--Agent:NodeRole=Sql"], invocation.HostArguments);
        Assert.False(AgentInvocation.Parse([]).CheckMode);
    }

    [Theory]
    [InlineData("--check-config", @"C:\a.json")]
    [InlineData("--check", "--check-config")]
    [InlineData("--check", "--check-config", "relative.json")]
    [InlineData("--check", @"--check-config=C:\a.json")]
    [InlineData("--check", "--check-config", @"C:\a.json", "--check-config", @"C:\b.json")]
    public void InvalidInvocationsThrow(params string[] args) =>
        Assert.Throws<ArgumentException>(() => AgentInvocation.Parse(args));
}
