using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace ServerPulse.Tests;

public sealed class HubFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key";
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("serverpulse-tests-");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting values reach the entry point before it validates its configuration.
        builder.UseSetting("Hub:ApiKey", ApiKey);
        builder.UseSetting("Hub:Nodes:NODE-A", "General");
        builder.UseSetting("Hub:HistoryPath", Path.Combine(_data.FullName, "hourly-peaks.json"));
        builder.UseSetting("Hub:Notifications:DiscordWebhookUrl", "");
        // Keep test alerts out of the Windows event log.
        builder.ConfigureLogging(logging => logging.ClearProviders());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _data.Exists)
            _data.Delete(recursive: true);
    }
}
