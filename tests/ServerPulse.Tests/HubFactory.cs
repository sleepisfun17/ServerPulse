using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace ServerPulse.Tests;

public sealed class HubFactory(string apiKey = HubFactory.ApiKey, IReadOnlyDictionary<string, string>? settings = null) : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key-0123456789";
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("serverpulse-tests-");

    public string DataDirectory => Path.Combine(_data.FullName, "hub");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting values reach the entry point before it validates its configuration.
        builder.UseSetting("Hub:ApiKey", apiKey);
        builder.UseSetting("Hub:Nodes:NODE-A", "General");
        builder.UseSetting("Hub:HistoryPath", Path.Combine(_data.FullName, "hourly-peaks.json"));
        builder.UseSetting("Hub:Notifications:DiscordWebhookUrl", "");
        builder.UseSetting("Hub:Tls:SelfSigned", "false");
        builder.UseSetting("Hub:Updates:Enabled", "false");
        builder.UseSetting("Hub:Ping:Enabled", "false");
        builder.UseSetting("Hub:DataPath", DataDirectory);
        foreach (var (name, value) in settings ?? new Dictionary<string, string>())
            builder.UseSetting(name, value);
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
