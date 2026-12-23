using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "sp-update-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _zip = Encoding.UTF8.GetBytes("pretend zip bytes");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private string Release(string tag = "v3.0.0", bool draft = false, bool prerelease = false, string host = "github.com")
    {
        var version = tag.TrimStart('v');
        return $$"""
            {"tag_name":"{{tag}}","draft":{{draft.ToString().ToLowerInvariant()}},"prerelease":{{prerelease.ToString().ToLowerInvariant()}},
             "assets":[{"name":"ServerPulse-Agent-Setup-{{version}}.exe","browser_download_url":"https://{{host}}/dl/setup.exe"},
                       {"name":"ServerPulse-Agent-{{version}}-win-x64.zip","browser_download_url":"https://{{host}}/dl/agent.zip"},
                       {"name":"SHA256SUMS.txt","browser_download_url":"https://{{host}}/dl/sums.txt"}]}
            """;
    }

    private UpdateService Create(string releaseJson, string? hash = null, string current = "2.3.0")
    {
        hash ??= Convert.ToHexStringLower(SHA256.HashData(_zip));
        var handler = new StubHandler(url => url.AbsolutePath switch
        {
            "/dl/agent.zip" => new ByteArrayContent(_zip),
            "/dl/setup.exe" => new ByteArrayContent(_zip),
            "/dl/sums.txt" => new StringContent($"{hash}  ServerPulse-Agent-3.0.0-win-x64.zip\n{hash}  ServerPulse-Agent-Setup-3.0.0.exe\n"),
            _ => new StringContent(releaseJson)
        });
        return new UpdateService(new HttpClient(handler), new UpdateOptions(), _directory, new FakeTimeProvider(), current);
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
    public void FindsHashesInChecksumFiles()
    {
        var hash = new string('b', 64);
        Assert.Equal(hash, UpdateService.FindHash($"{hash} *a.zip\r\n{new string('c', 64)}  b.zip", "a.zip"));
        Assert.Null(UpdateService.FindHash("nonsense", "a.zip"));
    }

    private sealed class StubHandler(Func<Uri, HttpContent> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = respond(request.RequestUri!) });
    }
}
