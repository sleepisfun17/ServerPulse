using System.Net;

namespace ServerPulse.Tests;

public sealed class DashboardAssetTests : IDisposable
{
    private const string Prefix = "ServerPulse.Web.";
    private readonly HubFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    public static TheoryData<string> EmbeddedAssets()
    {
        var data = new TheoryData<string>();
        foreach (var name in typeof(Program).Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)))
            data.Add(name[Prefix.Length..]);
        return data;
    }

    [Fact]
    public void WwwrootIsEmbedded() => Assert.NotEmpty(EmbeddedAssets());

    // A new wwwroot file needs a MapAsset line in Dashboard.MapAssets or it returns 404.
    [Theory]
    [MemberData(nameof(EmbeddedAssets))]
    public async Task EveryEmbeddedAssetIsServed(string file)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/" + file);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
