using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace ServerPulse.Agent;

/// <summary>
/// Asks the Hub once a minute whether an administrator queued an update for this computer. If so it downloads the package from the
/// Hub, checks its SHA-256, unpacks it and hands over to a short PowerShell script that swaps the files and restarts the service,
/// restoring the old files if the new version does not stay running. appsettings.json is never replaced.
/// </summary>
internal sealed class UpdateWorker(AgentSettings settings, HubEndpoints endpoints, ILogger<UpdateWorker> logger) : AgentWorker(logger)
{
    internal const string ServiceName = "ServerPulse.Agent";

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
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
            catch (Exception exception) when (exception is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException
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

        var work = Path.Combine(Path.GetTempPath(), "ServerPulse-update");
        if (Directory.Exists(work))
            Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        var zip = Path.Combine(work, "agent.zip");
        using (var package = await client.GetAsync(new Uri(endpoints.CheckUrl, "update/package" + query), HttpCompletionOption.ResponseHeadersRead, cancellationToken))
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

        var staging = Path.Combine(work, "files");
        ZipFile.ExtractToDirectory(zip, staging);
        if (!File.Exists(Path.Combine(staging, "ServerPulse.Agent.exe")))
        {
            logger.LogWarning("The update package does not contain ServerPulse.Agent.exe and was discarded.");
            return false;
        }

        var script = Path.Combine(work, "apply-update.ps1");
        await File.WriteAllTextAsync(script, ApplyScript, cancellationToken);
        logger.LogInformation("Applying update {Version}; the service will restart.", offer.Version);
        Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-InstallDirectory", AppContext.BaseDirectory.TrimEnd('\\'), "-Staging", staging, "-ServiceName", ServiceName },
            UseShellExecute = false,
            CreateNoWindow = true
        })?.Dispose();
        return true;
    }

    internal static Version CurrentVersion => typeof(UpdateWorker).Assembly.GetName().Version ?? new Version(0, 0);

    /// <summary>Only a strictly newer version with a well-formed SHA-256 is acted on, so a Hub can never push a downgrade.</summary>
    internal static bool IsAcceptable(UpdateOffer offer, Version current) =>
        Version.TryParse(offer.Version, out var version) && version.Major >= 0 && version > new Version(current.Major, current.Minor, Math.Max(current.Build, 0))
        && offer.Sha256.Length == 64 && offer.Sha256.All(Uri.IsHexDigit);

    private const string ApplyScript = """
        param([string] $InstallDirectory, [string] $Staging, [string] $ServiceName)
        $ErrorActionPreference = 'Stop'
        $log = Join-Path $env:ProgramData 'ServerPulse\update.log'
        New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
        function Write-Log($text) { Add-Content -Path $log -Value "$(Get-Date -Format s) $text" }
        $backup = "$Staging.backup"
        try {
            Write-Log "Updating $ServiceName in $InstallDirectory"
            Stop-Service -Name $ServiceName -Force
            (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
            New-Item -ItemType Directory -Force $backup | Out-Null
            Copy-Item -Path "$InstallDirectory\*" -Destination $backup -Recurse -Force
            Get-ChildItem -Path $Staging -Force | Where-Object { $_.Name -ne 'appsettings.json' } |
                Copy-Item -Destination $InstallDirectory -Recurse -Force
            Start-Service -Name $ServiceName
            Start-Sleep -Seconds 20
            if ((Get-Service -Name $ServiceName).Status -ne 'Running') { throw 'The new version did not stay running.' }
            Write-Log 'Update finished.'
        } catch {
            Write-Log "Update failed: $($_.Exception.Message). Restoring the previous version."
            try { Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue } catch { }
            if (Test-Path $backup) { Copy-Item -Path "$backup\*" -Destination $InstallDirectory -Recurse -Force }
            Start-Service -Name $ServiceName
        }
        """;
}

internal sealed record UpdateOffer(string Version, string Sha256);

[JsonSerializable(typeof(UpdateOffer), TypeInfoPropertyName = "Offer")]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class UpdateJson : JsonSerializerContext;
