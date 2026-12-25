using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>
/// Asks the Hub once a minute whether an administrator queued an update for this computer. If so it checks the signature of the release
/// manifest with the keys built into this program: the Hub only passes the manifest on and is not trusted. It then downloads the package
/// into a folder only administrators can open, compares it with the manifest, takes the Agent program out of it and hands over to a short
/// PowerShell script that swaps it and restarts the service, restoring the old program if the new version does not stay running.
/// appsettings.json is never replaced. With Agent:AllowRemoteUpdates set to false it never asks at all.
/// </summary>
internal sealed class UpdateWorker(AgentSettings settings, HubEndpoints endpoints, ILogger<UpdateWorker> logger, IReadOnlyList<string>? releaseKeys = null) : AgentWorker(logger)
{
    internal const string ServiceName = "ServerPulse.Agent";
    private readonly IReadOnlyList<string> _releaseKeys = releaseKeys ?? SignedRelease.Keys;
    private string? _lastRefusal;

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
        if (!settings.AllowRemoteUpdates)
        {
            logger.LogInformation("Updates from the Hub are turned off on this computer (Agent:AllowRemoteUpdates). Use the Agent setup to update.");
            return;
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

    internal async Task<bool> TryUpdateAsync(HttpClient client, CancellationToken cancellationToken)
    {
        if (!settings.AllowRemoteUpdates)
            return false;
        var query = $"?hostname={Uri.EscapeDataString(Environment.MachineName)}";
        var offerUrl = new Uri(endpoints.CheckUrl, "update" + query);
        using var offerResponse = await client.GetAsync(offerUrl, cancellationToken);
        if (offerResponse.StatusCode != HttpStatusCode.OK)
            return false;
        UpdateOffer? offer;
        try { offer = await offerResponse.Content.ReadFromJsonAsync(UpdateJson.Default.Offer, cancellationToken); }
        // An answer that cannot be read must not stop the Agent, or a broken Hub could keep every computer from reporting.
        catch (Exception exception) when (exception is JsonException or NotSupportedException or InvalidOperationException) { offer = null; }
        var (package, refusal) = offer?.Version is null || offer.Sha256 is null
            ? (null, new Refusal("content", "The Hub answered with an update offer that cannot be read, so it was refused."))
            : CheckOffer(offer, CurrentVersion, _releaseKeys);
        if (package is null)
        {
            await RefuseAsync(client, refusal!, query, cancellationToken);
            return false;
        }

        var work = UpdateStaging.Create(StagingParent);
        var handedOver = false;
        try
        {
            return handedOver = await PrepareAndApplyAsync(client, offer!.Version, package, query, work, cancellationToken);
        }
        finally
        {
            // Once the script runs, it needs the folder and removes it itself.
            if (!handedOver)
                Directory.Delete(work, recursive: true);
        }
    }

    private async Task<bool> PrepareAndApplyAsync(HttpClient client, string version, ReleaseFile expected, string query, string work, CancellationToken cancellationToken)
    {
        var zip = Path.Combine(work, "agent.zip");
        using (var package = await client.GetAsync(new Uri(endpoints.CheckUrl, "update/package" + query), HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            if (package.StatusCode != HttpStatusCode.OK)
                return false;
            await using var source = await package.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(zip);
            var buffer = new byte[81920];
            int read;
            // Nothing beyond the signed size is written; what is cut off no longer matches the hash.
            while (target.Length <= expected.Size && (read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        if (!await MatchesAsync(zip, expected, cancellationToken))
        {
            await RefuseAsync(client, new Refusal("content", $"The package of version {version} does not match the signed release manifest and was discarded."), query, cancellationToken);
            return false;
        }

        if (!UpdateStaging.ExtractExecutable(zip, work))
        {
            await RefuseAsync(client, new Refusal("content", $"The package of version {version} does not contain exactly one ServerPulse.Agent.exe and was discarded."), query, cancellationToken);
            return false;
        }

        var script = Path.Combine(work, "apply-update.ps1");
        await File.WriteAllTextAsync(script, ApplyScript, new UTF8Encoding(true), cancellationToken);
        logger.LogInformation("Applying update {Version}; the service will restart.", version);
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

    /// <summary>
    /// The Agent package this computer may install, or why it may not. Only the signed manifest counts: the offer has to agree with it, and
    /// the version has to be strictly newer, so a Hub can push neither its own program nor a downgrade.
    /// </summary>
    internal static (ReleaseFile? Package, Refusal? Refusal) CheckOffer(UpdateOffer offer, Version current, IReadOnlyList<string> keys)
    {
        if (string.IsNullOrEmpty(offer.Manifest) || string.IsNullOrEmpty(offer.Signature))
            return (null, new Refusal("signature", "The Hub offered an update without a signature, so it was refused. Update the Hub first; versions up to 3.5 cannot pass signatures on."));
        var bytes = new byte[SignedRelease.MaxManifestBytes];
        var manifest = Convert.TryFromBase64String(offer.Manifest, bytes, out var length) ? SignedRelease.Open(bytes[..length], offer.Signature, keys) : null;
        if (manifest is null)
            return (null, new Refusal("signature", "The Hub offered an update that is not signed with a ServerPulse release key, so it was refused."));
        if (manifest.File("Agent") is not { } package || manifest.Version != offer.Version || !package.Sha256.Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase))
            return (null, new Refusal("content", "The Hub offered an update that does not match its signed release manifest, so it was refused."));
        if (Version.Parse(manifest.Version) <= new Version(current.Major, current.Minor, Math.Max(current.Build, 0)))
            return (null, new Refusal(null, $"The Hub offered version {manifest.Version}, which is not newer than this Agent, so it was refused."));
        return (package, null);
    }

    internal static async Task<bool> MatchesAsync(string path, ReleaseFile expected, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return stream.Length == expected.Size
            && Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Logs a refusal once, not every minute, and tells the Hub so the administrator sees it.</summary>
    private async Task RefuseAsync(HttpClient client, Refusal refusal, string query, CancellationToken cancellationToken)
    {
        if (_lastRefusal != refusal.Message)
            logger.LogWarning("{Refusal}", refusal.Message);
        _lastRefusal = refusal.Message;
        if (refusal.Reason is null)
            return;
        // A Hub before 3.6 does not know this address; the log entry is all there is then.
        using var response = await client.PostAsJsonAsync(new Uri(endpoints.CheckUrl, "update/problem" + query), new UpdateProblem(refusal.Reason), UpdateJson.Default.UpdateProblem, cancellationToken);
    }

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

/// <summary>Manifest and Signature are missing when the Hub is older than 3.6.</summary>
internal sealed record UpdateOffer(string Version, string Sha256, string? Manifest = null, string? Signature = null);

/// <summary>Reason is what the Hub is told: "signature", "content" or nothing.</summary>
internal sealed record Refusal(string? Reason, string Message);

internal sealed record UpdateProblem(string Reason);

[JsonSerializable(typeof(UpdateOffer), TypeInfoPropertyName = "Offer")]
[JsonSerializable(typeof(UpdateProblem))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class UpdateJson : JsonSerializerContext;
