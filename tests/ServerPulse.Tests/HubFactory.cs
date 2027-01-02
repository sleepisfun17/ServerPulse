using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace ServerPulse.Tests;

public sealed class HubFactory(string apiKey = HubFactory.ApiKey, IReadOnlyDictionary<string, string>? settings = null, bool newInstall = false) : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key-0123456789";
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("serverpulse-tests-");

    public string DataDirectory => Path.Combine(_data.FullName, "hub");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Most tests look at the dashboard without an account, like an existing Hub with open viewing. A new Hub has no users.json.
        if (!newInstall)
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(Path.Combine(DataDirectory, "users.json"), """{"version":1,"requireViewerLogin":false,"users":[]}""");
        }
        // UseSetting values reach the entry point before it validates its configuration.
        builder.UseSetting("Hub:ApiKey", apiKey);
        builder.UseSetting("Hub:Nodes:NODE-A", "General");
        builder.UseSetting("Hub:HistoryPath", Path.Combine(_data.FullName, "hourly-peaks.json"));
        builder.UseSetting("Hub:Notifications:DiscordWebhookUrl", "");
        builder.UseSetting("Hub:Tls:SelfSigned", "false");
        builder.UseSetting("Hub:Updates:Enabled", "false");
        builder.UseSetting("Hub:Ping:Enabled", "false");
        builder.UseSetting("Hub:Connect:Enabled", "false");
        builder.UseSetting("Hub:Wol:Enabled", "false");
        builder.UseSetting("Hub:DataPath", DataDirectory);
        foreach (var (name, value) in settings ?? new Dictionary<string, string>())
            builder.UseSetting(name, value);
        // Keep test alerts out of the Windows event log.
        builder.ConfigureLogging(logging => logging.ClearProviders());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;
        // The history database can still be closing a moment after the host stops; give it a few tries instead of failing the test.
        for (var attempt = 1; _data.Exists; attempt++)
        {
            try
            {
                _data.Delete(recursive: true);
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
                _data.Refresh();
            }
        }
    }
}
