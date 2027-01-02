using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sp-update-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _zip = Encoding.UTF8.GetBytes("pretend zip bytes");
    private readonly FakeTimeProvider _clock = new();

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private static string Release(string tag = "v3.0.0", bool draft = false, bool prerelease = false, string host = "github.com", bool signed = true)
    {
        var version = tag.TrimStart('v');
        string[] names = [$"ServerPulse-Agent-Setup-{version}.exe", $"ServerPulse-Agent-{version}-win-x64.zip", "SHA256SUMS.txt", "manifest.json", .. signed ? new[] { "manifest.json.sig" } : []];
        return JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease, assets = names.Select(name => new { name, browser_download_url = $"https://{host}/dl/{name}" }) });
    }

    /// <summary>GitHub as the Hub sees it. By default the manifest is right and signed with a key the Hub knows.</summary>
    private UpdateService Create(string releaseJson, string? hash = null, string current = "2.3.0", byte[]? manifest = null, string? signature = null, string[]? keys = null)
    {
        manifest ??= TestRelease.Manifest("3.0.0", TestRelease.File("Agent", "3.0.0", _zip, hash), TestRelease.File("AgentSetup", "3.0.0", _zip, hash));
        signature ??= TestRelease.Sign(manifest);
        var handler = new StubHandler(url => Path.GetFileName(url.AbsolutePath) switch
        {
            "manifest.json" => new ByteArrayContent(manifest),
            "manifest.json.sig" => new StringContent(signature),
            // What an attacker can write into a release must not matter.
            "SHA256SUMS.txt" => new StringContent($"{TestRelease.Hex(_zip)}  ServerPulse-Agent-3.0.0-win-x64.zip\n"),
            "latest" => new StringContent(releaseJson),
            _ => new ByteArrayContent(_zip)
        });
        return new UpdateService(new HttpClient(handler), new UpdateOptions(), _directory, _clock, current, releaseKeys: keys ?? TestRelease.Keys);
    }

    private async Task AssertRefusedAsync(string error, UpdateService service)
    {
        await service.CheckAsync(CancellationToken.None);
        Assert.Contains(error, service.Info.Error);
        Assert.Null(service.LatestVersion);
        Assert.False(service.Queue("PC-1"));
        Assert.Contains("No newer", await service.RequestHubUpdateAsync(CancellationToken.None));
        Assert.Null(await service.GetAgentSetupAsync(CancellationToken.None));
        Assert.False(Directory.Exists(_directory));
        // Shown on the dashboard, so it has to be there in every language.
        Assert.Contains($"\"{service.Info.Error}\"", ScriptSandbox.Source("src/ServerPulse.Hub/wwwroot/i18n.js"));
    }

    [Fact]
    public async Task AReleaseWithoutAValidSignatureIsNeitherOfferedNorDownloaded()
    {
        var valid = TestRelease.Manifest("3.0.0", TestRelease.File("Agent", "3.0.0", _zip));
        await AssertRefusedAsync("is not signed", Create(Release(signed: false)));
        await AssertRefusedAsync("signature of the newest release is not valid", Create(Release(), signature: ""));
        await AssertRefusedAsync("signature of the newest release is not valid", Create(Release(), manifest: valid, signature: TestRelease.Sign(valid, wrongKey: true)));
        await AssertRefusedAsync("signature of the newest release is not valid", Create(Release(), manifest: TestRelease.Tamper(valid, "3.0.0", "3.0.9"), signature: TestRelease.Sign(valid)));
        await AssertRefusedAsync("signature of the newest release is not valid", Create(Release(), manifest: new byte[70_000]));
        await AssertRefusedAsync("no release keys", Create(Release(), keys: []));
    }

    [Fact]
    public async Task ASignedManifestOfAnotherVersionOrComponentIsRefused()
    {
        // An old release with its valid signature, published again under a higher number.
        await AssertRefusedAsync("does not match its signed manifest", Create(Release("v9.0.0")));
        await AssertRefusedAsync("does not match its signed manifest", Create(Release(), manifest: TestRelease.Manifest("3.0.0", TestRelease.File("Hub", "3.0.0", _zip))));
    }

    [Fact]
    public async Task ThePackageIsOfferedWithTheManifestAndSignatureUnchanged()
    {
        var manifest = TestRelease.Manifest("3.0.0", TestRelease.File("Agent", "3.0.0", _zip));
        var service = Create(Release(), manifest: manifest);
        await service.CheckAsync(CancellationToken.None);
        service.Queue("PC-1");
        var offer = (await service.GetOfferAsync("PC-1", CancellationToken.None))!.Value.Offer;
        Assert.Equal(manifest, Convert.FromBase64String(offer.Manifest));
        Assert.NotNull(SignedRelease.Open(Convert.FromBase64String(offer.Manifest), offer.Signature, TestRelease.Keys));
    }

    [Fact]
    public async Task ARefusalOfAnAgentIsShownUntilTheNextAttempt()
    {
        var service = Create(Release());
        await service.CheckAsync(CancellationToken.None);
        Assert.False(service.MarkRefused("PC-1", "signature"));   // nothing was sent to it
        service.Queue("PC-1");
        Assert.False(service.MarkRefused("PC-1", "<anything>"));
        Assert.True(service.MarkRefused("pc-1", "signature"));
        Assert.Equal("signature", service.Info.Refused!["PC-1"]);
        Assert.Empty(service.Info.Queued);
        Assert.Null(await service.GetOfferAsync("PC-1", CancellationToken.None));

        service.Queue("PC-1");
        Assert.Empty(service.Info.Refused!);
        service.Unqueue("PC-1");
        service.MarkDelivered("PC-1");
        Assert.True(service.MarkRefused("PC-1", "content"));
        Assert.Empty(service.Info.Installing!);
    }

    [Fact]
    public async Task AQueuedComputerThatDoesNotAskIsPointedOut()
    {
        var service = Create(Release());
        await service.CheckAsync(CancellationToken.None);
        service.Queue("PC-1");
        Assert.Empty(service.Info.Waiting!);
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(["PC-1"], service.Info.Waiting!);
        await service.GetOfferAsync("PC-1", CancellationToken.None);
        Assert.Empty(service.Info.Waiting!);
    }

    [Fact]
    public async Task NewerReleaseIsOfferedOnlyAfterQueueing()
    {
        var service = Create(Release());
        await service.CheckAsync(CancellationToken.None);
        Assert.True(service.Info.Available);
        Assert.Equal("3.0.0", service.Info.LatestVersion);
        Assert.Null(await service.GetOfferAsync("PC-1", CancellationToken.None));

        Assert.True(service.Queue("PC-1"));
        var offer = await service.GetOfferAsync("PC-1", CancellationToken.None);
        Assert.NotNull(offer);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(_zip)), offer.Value.Offer.Sha256);
        Assert.Equal(_zip, await File.ReadAllBytesAsync(offer.Value.Path));
    }

    [Fact]
    public async Task ChecksumMismatchDiscardsThePackage()
    {
        var service = Create(Release(), hash: new string('a', 64));
        await service.CheckAsync(CancellationToken.None);
        service.Queue("PC-1");
        Assert.Null(await service.GetOfferAsync("PC-1", CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(_directory, "*.zip", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("v3.0.0", true, false, "github.com")]
    [InlineData("v3.0.0", false, true, "github.com")]
    [InlineData("v3.0.0", false, false, "evil.example")]
    public async Task UnsuitableReleasesAreNotOffered(string tag, bool draft, bool prerelease, string host)
    {
        var service = Create(Release(tag, draft, prerelease, host));
        await service.CheckAsync(CancellationToken.None);
        Assert.False(service.Info.Available);
        Assert.False(service.Queue("PC-1"));
    }

    [Fact]
    public async Task AgentsCanBeUpdatedEvenWhenTheHubIsAlreadyOnTheLatestRelease()
    {
        var service = Create(Release(), current: "3.0.0");
        await service.CheckAsync(CancellationToken.None);
        Assert.True(service.Queue("PC-1"));
        Assert.NotNull(await service.GetOfferAsync("PC-1", CancellationToken.None));

        var latest = Create(Release(), current: "3.0.0");
        await latest.CheckAsync(CancellationToken.None);
        Assert.Equal("3.0.0", latest.LatestVersion);
        Assert.False(UpdateService.IsNewer("3.0.0", "3.0.0"));
    }

    [Fact]
    public async Task TheAgentSetupIsFetchedOnRequestAndOnlyWhenItsChecksumMatches()
    {
        // No CheckAsync first: right after a Hub start the setup must still be available.
        var setup = await Create(Release()).GetAgentSetupAsync(CancellationToken.None);
        Assert.NotNull(setup);
        Assert.Equal("3.0.0", setup.Value.Version);
        Assert.Equal("ServerPulse-Agent-Setup-3.0.0.exe", Path.GetFileName(setup.Value.Path));
        Assert.Equal(_zip, await File.ReadAllBytesAsync(setup.Value.Path));

        Assert.Null(await Create(Release(), hash: new string('a', 64)).GetAgentSetupAsync(CancellationToken.None));
    }

    [Fact]
    public async Task NewerReleaseClearsPreviousDeliveryAndRefusalState()
    {
        var currentTag = "v3.9.1";
        var handler = new StubHandler(uri =>
        {
            var version = currentTag.TrimStart('v');
            if (uri.Host == "api.github.com")
                return new StringContent(Release(currentTag), Encoding.UTF8, "application/json");
            var manifest = TestRelease.Manifest(version, TestRelease.File("Agent", version, _zip), TestRelease.File("AgentSetup", version, _zip));
            if (uri.AbsolutePath.EndsWith("manifest.json", StringComparison.Ordinal))
                return new ByteArrayContent(manifest);
            if (uri.AbsolutePath.EndsWith("manifest.json.sig", StringComparison.Ordinal))
                return new StringContent(TestRelease.Sign(manifest));
            return new ByteArrayContent(_zip);
        });
        var service = new UpdateService(new HttpClient(handler), new UpdateOptions(), _directory, _clock, "3.9.0", releaseKeys: TestRelease.Keys);

        await service.CheckAsync(CancellationToken.None);
        service.MarkDelivered("PC-1");
        _clock.Advance(TimeSpan.FromHours(11));
        Assert.True(service.Info.Stalled!.ContainsKey("PC-1"));

        // Discovering 3.10.0 must not blame PC-1 for the old 3.9.1 delivery.
        currentTag = "v3.10.0";
        await service.CheckAsync(CancellationToken.None);
        Assert.Equal("3.10.0", service.LatestVersion);
        Assert.Empty(service.Info.Stalled!);
        Assert.Empty(service.Info.Installing!);
        Assert.Empty(service.Info.Refused!);
    }

    private sealed class StubHandler(Func<Uri, HttpContent> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(request.RequestUri!) });
    }
}
