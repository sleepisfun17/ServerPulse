using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Serialization;

namespace ServerPulse.Agent;

/// <summary>
/// Asks the Hub once a minute whether an administrator queued an update for this computer. If so it downloads the package from the
/// Hub into a folder only administrators can open, checks its SHA-256, takes the Agent program out of it and hands over to a short PowerShell script that swaps it and restarts the service,
/// restoring the old program if the new version does not stay running. appsettings.json is never replaced.
/// </summary>
internal sealed class UpdateWorker(AgentSettings settings, HubEndpoints endpoints, ILogger<UpdateWorker> logger) : AgentWorker(logger)
{
    internal const string ServiceName = "ServerPulse.Agent";

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        // Longer than the script of an update that just installed this version still needs its folder.
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            {
                logger.LogWarning("Updates from the Hub are off because the Agent does not run as LocalSystem or an administrator. Use the Agent setup.");
                return;
            }
        }
        try
        {
            UpdateStaging.RemoveLegacy(Path.GetTempPath());
            UpdateStaging.RemoveOld(StagingParent, DateTime.UtcNow);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            logger.LogWarning("Files of an earlier update could not be removed: {Reason}", exception.GetType().Name);
        }
        using var client = HubClient.Create(settings.ApiKey, settings.CertificatePin);
        client.Timeout = TimeSpan.FromMinutes(10);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                if (await TryUpdateAsync(client, stoppingToken))
                    return;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception or TaskCanceledException && !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("The update could not be applied: {Reason}", exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task<bool> TryUpdateAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var query = $"?hostname={Uri.EscapeDataString(Environment.MachineName)}";
        var offerUrl = new Uri(endpoints.CheckUrl, "update" + query);
        using var offerResponse = await client.GetAsync(offerUrl, cancellationToken);
        if (offerResponse.StatusCode != HttpStatusCode.OK)
            return false;
        var offer = await offerResponse.Content.ReadFromJsonAsync(UpdateJson.Default.Offer, cancellationToken);
        if (offer is null || !IsAcceptable(offer, CurrentVersion))
            return false;

        var work = UpdateStaging.Create(StagingParent);
        var handedOver = false;
        try
        {
            return handedOver = await PrepareAndApplyAsync(client, offer, new Uri(endpoints.CheckUrl, "update/package" + query), work, cancellationToken);
        }
        finally
        {
            // Once the script runs, it needs the folder and removes it itself.
            if (!handedOver)
                Directory.Delete(work, recursive: true);
        }
    }

    private async Task<bool> PrepareAndApplyAsync(HttpClient client, UpdateOffer offer, Uri packageUrl, string work, CancellationToken cancellationToken)
    {
        var zip = Path.Combine(work, "agent.zip");
        using (var package = await client.GetAsync(packageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (package.StatusCode != HttpStatusCode.OK)
                return false;
            await using var source = await package.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(zip);
            await source.CopyToAsync(target, cancellationToken);
        }

        await using (var stream = File.OpenRead(zip))
        {
            if (!Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)).Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("The downloaded update did not match its checksum and was discarded.");
                return false;
            }
        }

        if (!UpdateStaging.ExtractExecutable(zip, work))
        {
            logger.LogWarning("The update package does not contain exactly one ServerPulse.Agent.exe and was discarded.");
            return false;
        }

        var script = Path.Combine(work, "apply-update.ps1");
        await File.WriteAllTextAsync(script, ApplyScript, new UTF8Encoding(true), cancellationToken);
        logger.LogInformation("Applying update {Version}; the service will restart.", offer.Version);
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-InstallDirectory", AppContext.BaseDirectory.TrimEnd('\\'), "-Work", work, "-ServiceName", ServiceName },
            UseShellExecute = false,
            CreateNoWindow = true
        })?.Dispose();
        return true;
    }

    private static string StagingParent => Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

    internal static Version CurrentVersion => typeof(UpdateWorker).Assembly.GetName().Version ?? new Version(0, 0);

    /// <summary>Only a strictly newer version with a well-formed SHA-256 is acted on, so a Hub can never push a downgrade.</summary>
    internal static bool IsAcceptable(UpdateOffer offer, Version current) =>
        Version.TryParse(offer.Version, out var version) && version.Major >= 0 && version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0))
        && offer.Sha256.Length == 64 && offer.Sha256.All(Uri.IsHexDigit);

    internal static string ApplyScript
    {
        get
        {
            using var stream = typeof(UpdateWorker).Assembly.GetManifestResourceStream("ServerPulse.Agent.Apply-AgentUpdate.ps1")!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}

internal sealed record UpdateOffer(string Version, string Sha256);

[JsonSerializable(typeof(UpdateOffer), TypeInfoPropertyName = "Offer")]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class UpdateJson : JsonSerializerContext;
