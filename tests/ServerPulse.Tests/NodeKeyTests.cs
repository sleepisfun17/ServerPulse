using System.Net;
using System.Text;

namespace ServerPulse.Tests;

public sealed class NodeKeyTests : IDisposable
{
    private const string NodeAKey = "node-a-key-0123456789";
    private const string NodeBKey = "node-b-key-0123456789";
    private readonly HubFactory _factory = new(settings: new Dictionary<string, string>
    {
        ["Hub:Nodes:NODE-B"] = "General",
        ["Hub:NodeKeys:NODE-A"] = NodeAKey,
        ["Hub:NodeKeys:NODE-B"] = NodeBKey
    });
    private readonly HttpClient _client;

    public NodeKeyTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpStatusCode> PostAsync(string hostname, string key, string path = "/api/ingest")
    {
        var body = path == "/api/ingest" ? TestData.Json(TestData.Sample(hostname)) : $"{{\"hostname\":\"{hostname}\"}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Api-Key", key);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task NodeAcceptsOnlyItsOwnKey()
    {
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("NODE-A", NodeAKey));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("NODE-B", NodeBKey));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("NODE-A", HubFactory.ApiKey));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("NODE-A", NodeBKey));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("NODE-B", NodeAKey));
    }

    [Fact]
    public async Task AgentCheckUsesTheNodeKey()
    {
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("NODE-A", NodeAKey, "/api/agent/check"));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("NODE-A", HubFactory.ApiKey, "/api/agent/check"));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("NODE-A", "unknown-key-0123456789", "/api/agent/check"));
    }

    [Theory]
    [InlineData("/api/ingest")]
    [InlineData("/api/agent/check")]
    [InlineData("/api/agent/update")]
    public async Task ANameThatWindowsShortensStillNeedsTheNodeKey(string path)
    {
        const string name = "FIFTEEN-LETTERS";
        using var factory = new HubFactory(settings: new Dictionary<string, string> { [$"Hub:Nodes:{name}"] = "General", [$"Hub:NodeKeys:{name}"] = NodeAKey });
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NoContent, await StatusAsync(name, NodeAKey));
        foreach (var hostname in new[] { name, name + "X", name.ToLowerInvariant() + "-longer" })
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(hostname, HubFactory.ApiKey));

        async Task<HttpStatusCode> StatusAsync(string hostname, string key)
        {
            using var request = path == "/api/agent/update" ? new HttpRequestMessage(HttpMethod.Get, $"{path}?hostname={hostname}")
                : new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(path == "/api/ingest" ? TestData.Json(TestData.Sample(hostname)) : $"{{\"hostname\":\"{hostname}\"}}", Encoding.UTF8, "application/json")
                };
            request.Headers.Add("X-Api-Key", key);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task UnknownHostnameStillRejectedWithSharedKey()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("STRANGER", HubFactory.ApiKey));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("STRANGER", NodeAKey));
    }
}

public sealed class ApiKeysTests
{
    private static readonly string[] Roster = ["NODE-A", "NODE-B"];

    private static Exception Rejects(string? shared, params (string Host, string? Key)[] nodes) =>
        Assert.Throws<InvalidOperationException>(() => ServerPulse.Hub.ApiKeys.Create(shared,
            nodes.ToDictionary(n => n.Host, n => n.Key, StringComparer.OrdinalIgnoreCase), Roster));

    [Fact]
    public void RejectsInvalidNodeKeys()
    {
        const string shared = "shared-key-0123456789";
        Assert.Contains("not listed", Rejects(shared, ("STRANGER", "node-key-0123456789")).Message);
        Assert.Contains("at least 16", Rejects(shared, ("NODE-A", "short")).Message);
        Assert.Contains("printable", Rejects(shared, ("NODE-A", "has space in key 0123")).Message);
        Assert.Contains("printable", Rejects(shared, ("NODE-A", null)).Message);
        Assert.Contains("must differ", Rejects(shared, ("NODE-A", shared)).Message);
        Assert.Contains("must differ", Rejects(shared, ("NODE-A", "same-key-0123456789"), ("NODE-B", "same-key-0123456789")).Message);
    }

    [Fact]
    public void NodeWithoutOwnKeyUsesSharedKey()
    {
        var keys = ServerPulse.Hub.ApiKeys.Create("shared-key-0123456789",
            new Dictionary<string, string?> { ["node-a"] = "node-key-0123456789" }, Roster);

        Assert.True(keys.Authorizes("NODE-B", "shared-key-0123456789"));
        Assert.False(keys.Authorizes("NODE-A", "shared-key-0123456789"));
        Assert.True(keys.Authorizes("NODE-A", "node-key-0123456789"));
        Assert.True(keys.IsKnown("node-key-0123456789"));
        Assert.False(keys.IsKnown("nope"));
    }
}
