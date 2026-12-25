using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class HubUpdateTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sp-hubupd-" + Guid.NewGuid().ToString("N"));
    private string _install => Path.Combine(_directory, "install");
    private string Request => Path.Combine(_directory, "updates", "hub-update.request.json");
    private readonly byte[] _hubZip = Encoding.UTF8.GetBytes("pretend hub zip");
    private readonly byte[] _agentZip = Encoding.UTF8.GetBytes("pretend agent zip");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private static string Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private async Task<UpdateService> ReadyAsync(bool withHubAsset = true, string? hubHash = null, string current = "3.0.0")
    {
        var release = $$"""
            {"tag_name":"v3.0.1","draft":false,"prerelease":false,"assets":[
             {"name":"ServerPulse-Agent-3.0.1-win-x64.zip","browser_download_url":"https://github.com/dl/agent.zip"},
             {{(withHubAsset ? """{"name":"ServerPulse-Hub-3.0.1-win-x64.zip","browser_download_url":"https://github.com/dl/hub.zip"},""" : "")}}
             {"name":"manifest.json","browser_download_url":"https://github.com/dl/manifest.json"},
             {"name":"manifest.json.sig","browser_download_url":"https://github.com/dl/manifest.json.sig"}]}
            """;
        var manifest = TestRelease.Manifest("3.0.1", TestRelease.File("Agent", "3.0.1", _agentZip), TestRelease.File("Hub", "3.0.1", _hubZip, hubHash));
        var handler = new Stub(url => url.AbsolutePath switch
        {
            "/dl/agent.zip" => new ByteArrayContent(_agentZip),
            "/dl/hub.zip" => new ByteArrayContent(_hubZip),
            "/dl/manifest.json" => new ByteArrayContent(manifest),
            "/dl/manifest.json.sig" => new StringContent(TestRelease.Sign(manifest)),
            _ => new StringContent(release)
        });
        var service = new UpdateService(new HttpClient(handler), new UpdateOptions(), _directory, new FakeTimeProvider(DateTimeOffset.Parse("2026-12-19T00:00:00Z")), current, _install, TestRelease.Keys);
        await service.CheckAsync(CancellationToken.None);
        return service;
    }

    private void InstallUpdater()
    {
        Directory.CreateDirectory(_install);
        File.WriteAllText(Path.Combine(_install, "hub-updater.txt"), "2");
    }

    [Fact]
    public async Task WithoutTheUpdaterTheAdministratorIsToldToRunSetup()
    {
        var service = await ReadyAsync();
        Assert.Contains("no updater", await service.RequestHubUpdateAsync(CancellationToken.None));
        Assert.False(service.HubUpdate.UpdaterInstalled);
    }

    [Fact]
    public async Task RequestHoldsTheVerifiedZipAndItsHash()
    {
        var service = await ReadyAsync();
        InstallUpdater();
        Assert.Null(await service.RequestHubUpdateAsync(CancellationToken.None));
        Assert.True(service.HubUpdate.Pending);

        var request = JsonDocument.Parse(File.ReadAllText(Path.Combine(_directory, "updates", "hub-update.request.json"))).RootElement;
        Assert.Equal("3.0.1", request.GetProperty("version").GetString());
        Assert.Equal(Hex(_hubZip), request.GetProperty("sha256").GetString());
        Assert.NotNull(SignedRelease.Open(request.GetProperty("manifest").GetBytesFromBase64(), request.GetProperty("signature").GetString(), TestRelease.Keys));
        var zip = request.GetProperty("zip").GetString()!;
        Assert.Equal(_hubZip, await File.ReadAllBytesAsync(zip));
        Assert.StartsWith(Path.Combine(_directory, "updates"), zip);
        Assert.Contains("already waiting", await service.RequestHubUpdateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task WrongChecksumOrMissingAssetCreatesNoRequest()
    {
        InstallUpdater();
        var bad = await ReadyAsync(hubHash: new string('a', 64));
        Assert.NotNull(await bad.RequestHubUpdateAsync(CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(_directory, "updates", "hub-update.request.json")));

        var missing = await ReadyAsync(withHubAsset: false);
        Assert.Contains("no verifiable Hub package", await missing.RequestHubUpdateAsync(CancellationToken.None));
        var same = await ReadyAsync(current: "3.0.1");
        Assert.Contains("No newer", await same.RequestHubUpdateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ResultFromTheScriptIsReported()
    {
        var service = await ReadyAsync();
        InstallUpdater();
        File.WriteAllText(Path.Combine(_install, "hub-update.result.json"),
            """{"state":"restored","version":"3.0.1","message":"The update failed. The previous version was put back.","finishedUtc":"2026-12-19T00:00:00Z"}""");
        var state = service.HubUpdate;
        Assert.Equal("restored", state.ResultState);
        Assert.Contains("previous version", state.Message);

        File.WriteAllText(Path.Combine(_install, "hub-update.result.json"),
            """{"state":"ok","version":"3.0.1","message":"Hub updated.","finishedUtc":"2026-12-19T00:00:00Z"}""");
        Assert.Null(service.HubUpdate.ResultState);   // 3.0.1 is not the version that runs, so a success from an older attempt is hidden
    }

    [Fact]
    public async Task ARequestIsPendingUntilTheUpdaterNamesItInItsResult()
    {
        var service = await ReadyAsync();
        InstallUpdater();
        Assert.Null(await service.RequestHubUpdateAsync(CancellationToken.None));
        var id = Hex(await File.ReadAllBytesAsync(Request));
        var result = Path.Combine(_install, "hub-update.result.json");

        File.WriteAllText(result, $$"""{"state":"working","request":"{{id}}"}""");
        Assert.True(service.HubUpdate.Pending);
        File.WriteAllText(result, """{"state":"failed","version":"3.0.1","message":"An earlier one.","request":"other"}""");
        Assert.True(service.HubUpdate.Pending);
        Assert.Null(service.HubUpdate.ResultState);

        File.WriteAllText(result, $$"""{"state":"restored","version":"3.0.1","message":"Put back.","request":"{{id}}"}""");
        Assert.False(service.HubUpdate.Pending);
        Assert.Equal("restored", service.HubUpdate.ResultState);
        Assert.Null(await service.RequestHubUpdateAsync(CancellationToken.None));   // and it can be tried again
    }

    [Fact]
    public async Task TheUpdaterOfAnOlderVersionIsNotUsed()
    {
        var service = await ReadyAsync();
        Directory.CreateDirectory(Path.Combine(_directory, "updates"));
        File.WriteAllText(Path.Combine(_directory, "updates", "updater-installed.txt"), "installed");
        Assert.True(service.HubUpdate.UpdaterOutdated);
        Assert.False(service.HubUpdate.UpdaterInstalled);
        Assert.Contains("no updater", await service.RequestHubUpdateAsync(CancellationToken.None));
        Assert.False(File.Exists(Request));

        InstallUpdater();
        Assert.False(service.HubUpdate.UpdaterOutdated);
    }

    private sealed class Stub(Func<Uri, HttpContent> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(request.RequestUri!) });
    }
}
