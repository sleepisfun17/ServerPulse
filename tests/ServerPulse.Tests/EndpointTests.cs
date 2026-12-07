using System.Net;
using System.Text;

namespace ServerPulse.Tests;

public sealed class EndpointTests : IDisposable
{
    private readonly HubFactory _factory = new();
    private readonly HttpClient _client;

    public EndpointTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<HttpStatusCode> PostAsync(string path, string body, string? key = HubFactory.ApiKey,
        string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType)
        };
        if (key is not null)
            request.Headers.Add("X-Api-Key", key);
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task IngestStatusCodes()
    {
        var valid = TestData.Json(TestData.Sample());

        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("/api/ingest", valid, key: null));
        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("/api/ingest", valid, key: "wrong"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            await PostAsync("/api/ingest", valid, contentType: "text/plain"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            await PostAsync("/api/ingest", new string(' ', 64 * 1024) + valid));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/ingest", "{"));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/ingest", "null"));
        Assert.Equal(HttpStatusCode.BadRequest,
            await PostAsync("/api/ingest", TestData.Json(TestData.Sample(cpu: 200))));
        Assert.Equal(HttpStatusCode.Forbidden,
            await PostAsync("/api/ingest", TestData.Json(TestData.Sample("STRANGER"))));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("/api/ingest", valid));
    }

    [Fact]
    public async Task AgentCheckValidatesKeyAndRoster()
    {
        const string known = "{\"hostname\":\"NODE-A\"}";

        Assert.Equal(HttpStatusCode.Unauthorized, await PostAsync("/api/agent/check", known, key: null));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/agent/check", "{\"hostname\":\"\"}"));
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/agent/check", "{\"hostname\":\"STRANGER\"}"));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("/api/agent/check", known));
        Assert.Contains("\"OFFLINE\"", await _client.GetStringAsync("/api/nodes"));
    }

    [Fact]
    public async Task NodesReflectAcceptedSamples()
    {
        await PostAsync("/api/ingest", TestData.Json(TestData.Sample()));

        using var response = await _client.GetAsync("/api/nodes");
        var body = await response.Content.ReadAsStringAsync();

        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Contains("NODE-A", body);
        Assert.Contains("\"ONLINE\"", body);
    }
}
