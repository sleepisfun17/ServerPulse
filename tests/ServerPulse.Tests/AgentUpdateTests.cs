extern alias AgentApp;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentApp::ServerPulse.Agent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

public sealed class AgentUpdateTests
{
    private static readonly byte[] Zip = "pretend zip"u8.ToArray();
    private static readonly Version Current = new(3, 0, 0, 0);

    private static UpdateOffer Offer(string version = "3.0.1", bool wrongKey = false, string component = "Agent", string? offeredVersion = null, string? offeredHash = null)
    {
        var manifest = TestRelease.Manifest(version, TestRelease.File(component, version, Zip));
        return new UpdateOffer(offeredVersion ?? version, offeredHash ?? TestRelease.Hex(Zip), Convert.ToBase64String(manifest), TestRelease.Sign(manifest, wrongKey));
    }

    private static string? Reason(UpdateOffer offer)
    {
        var (package, refusal) = UpdateWorker.CheckOffer(offer, Current, TestRelease.Keys);
        Assert.True(package is null != refusal is null);
        return package is null ? refusal!.Reason ?? "older" : null;
    }

    [Theory]
    [InlineData("3.0.1", null)]
    [InlineData("3.1.0", null)]
    [InlineData("3.0.0", "older")]
    [InlineData("2.9.9", "older")]
    [InlineData("nonsense", "signature")]
    public void OnlyNewerSignedVersionsAreAccepted(string version, string? reason) => Assert.Equal(reason, Reason(Offer(version)));

    [Fact]
    public void TheAgentChecksTheSignatureItself()
    {
        var valid = Offer();
        Assert.Equal("signature", Reason(new UpdateOffer("3.0.1", TestRelease.Hex(Zip))));   // what a Hub before 3.6 sends
        Assert.Equal("signature", Reason(valid with { Signature = "" }));
        Assert.Equal("signature", Reason(valid with { Manifest = "%%%" }));
        Assert.Equal("signature", Reason(Offer(wrongKey: true)));
        var changed = TestRelease.Tamper(Convert.FromBase64String(valid.Manifest!), "3.0.1", "3.0.2");
        Assert.Equal("signature", Reason(valid with { Version = "3.0.2", Manifest = Convert.ToBase64String(changed) }));
        Assert.Equal("signature", UpdateWorker.CheckOffer(valid, Current, []).Refusal?.Reason);
    }

    [Fact]
    public void TheOfferMustMatchTheSignedManifest()
    {
        Assert.Equal("content", Reason(Offer(component: "Hub")));
        Assert.Equal("content", Reason(Offer(offeredVersion: "3.0.2")));
        Assert.Equal("content", Reason(Offer(offeredHash: new string('a', 64))));
        // An old signed release cannot be passed off as a new one.
        Assert.Equal("content", Reason(Offer("2.9.9", offeredVersion: "3.0.1")));
    }

    [Fact]
    public async Task AChangedPackageDoesNotMatch()
    {
        var file = Path.GetTempFileName();
        try
        {
            var expected = TestRelease.File("Agent", "3.0.1", Zip);
            await File.WriteAllBytesAsync(file, Zip);
            Assert.True(await UpdateWorker.MatchesAsync(file, expected, CancellationToken.None));
            Assert.False(await UpdateWorker.MatchesAsync(file, expected with { Size = Zip.Length + 1 }, CancellationToken.None));
            await File.WriteAllBytesAsync(file, [.. Zip[..^1], (byte)'X']);
            Assert.False(await UpdateWorker.MatchesAsync(file, expected, CancellationToken.None));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task ARefusedOfferIsReportedAndThePackageIsNeverRequested()
    {
        var requests = await RequestsAsync(new AgentSettings(), new UpdateOffer("99.0.0", TestRelease.Hex(Zip)));
        Assert.Equal(["GET /api/agent/update", """POST /api/agent/update/problem {"reason":"signature"}"""], requests);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"version":"99.0.0","sha256":"a","manifest":{"not":"text"},"signature":"a"}""")]
    public async Task AnOfferThatCannotBeReadIsRefusedInsteadOfStoppingTheAgent(string answer)
    {
        var requests = await RequestsAsync(new AgentSettings(), null, answer);
        Assert.Equal(["GET /api/agent/update", """POST /api/agent/update/problem {"reason":"content"}"""], requests);
    }

    [Fact]
    public async Task WithRemoteUpdatesOffTheHubIsNeverAsked() =>
        Assert.Empty(await RequestsAsync(new AgentSettings { AllowRemoteUpdates = false }, Offer("99.0.0")));

    [Fact]
    public void RemoteUpdatesAreAllowedUnlessTheSettingSaysNo()
    {
        Assert.True(Bind("""{"Agent":{"HubUrl":"https://hub:7043"}}""").AllowRemoteUpdates);
        Assert.False(Bind("""{"Agent":{"AllowRemoteUpdates":false}}""").AllowRemoteUpdates);
        Assert.True(Bind(ScriptSandbox.Source("src/ServerPulse.Agent/appsettings.json")).AllowRemoteUpdates);

        static AgentSettings Bind(string json) =>
            new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build().GetSection("Agent").Get<AgentSettings>()!;
    }

    private static async Task<List<string>> RequestsAsync(AgentSettings settings, UpdateOffer? offer, string? answer = null)
    {
        var requests = new List<string>();
        using var client = new HttpClient(new Stub(async request =>
        {
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {(request.Content is null ? "" : await request.Content.ReadAsStringAsync())}".Trim());
            return request.RequestUri.AbsolutePath == "/api/agent/update"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer ?? JsonSerializer.Serialize(offer, JsonSerializerOptions.Web), Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        var worker = new UpdateWorker(settings, new HubEndpoints(new("http://hub/api/ingest"), new("http://hub/api/agent/check")), NullLogger<UpdateWorker>.Instance, TestRelease.Keys);
        Assert.False(await worker.TryUpdateAsync(client, CancellationToken.None));
        return requests;
    }

    private sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
