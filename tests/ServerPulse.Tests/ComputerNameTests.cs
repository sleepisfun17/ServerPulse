using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class ComputerNameTests
{
    [Theory]
    [InlineData("OFFICE-SERVER-01", "OFFICE-SERVER-0")]
    [InlineData("OFFICE-SERVER-0", "OFFICE-SERVER-0")]
    [InlineData("SQL-VM", "SQL-VM")]
    public void NamesAreShortenedToWhatWindowsReports(string name, string expected) =>
        Assert.Equal(expected, ComputerNames.Normalize(name));

    [Fact]
    public void TwoNamesThatCollideAreRejectedWithAClearMessage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Hub:Nodes:ABCDEFGHIJKLMNO-ONE"] = "General",
            ["Hub:Nodes:ABCDEFGHIJKLMNO-TWO"] = "General"
        }).Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ComputerNames.ToDictionary(configuration.GetSection("Hub:Nodes").GetChildren(), node => node.Value, "Hub:Nodes"));

        Assert.Contains("15-character", exception.Message);
    }

    [Fact]
    public async Task AFullLengthRosterNameAcceptsTheAgentsShortenedHostname()
    {
        using var factory = new HubFactory(settings: new Dictionary<string, string> { ["Hub:Nodes:OFFICE-SERVER-01"] = "General" });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest")
        {
            Content = new StringContent(TestData.Json(TestData.Sample("OFFICE-SERVER-0")), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Api-Key", HubFactory.ApiKey);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }
}
