using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class UpdateOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>GitHub "owner/name" whose published releases are offered.</summary>
    public string Repository { get; set; } = "sleepisfun17/ServerPulse";
    public int CheckHours { get; set; } = 24;
    public long MaxPackageBytes { get; set; } = 200L * 1024 * 1024;

    public void Validate()
    {
        var parts = Repository.Split('/');
        if (parts.Length != 2 || parts.Any(part => part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new InvalidOperationException("Hub:Updates:Repository must look like owner/name.");
        if (CheckHours is < 1 or > 168)
            throw new InvalidOperationException("Hub:Updates:CheckHours must be between 1 and 168.");
    }
}

internal sealed record UpdateInfo(string CurrentVersion, string? LatestVersion, bool Available, DateTimeOffset? CheckedUtc, string? Error,
    string[] Queued, bool Enabled, string[]? Installing = null, Dictionary<string, string>? Stalled = null,
    string[]? Waiting = null, Dictionary<string, string>? Refused = null);

/// <summary>Manifest (base64 of its exact bytes) and Signature let the Agent check the release itself. Agents before 3.6 ignore both.</summary>
internal sealed record AgentUpdateOffer(string Version, string Sha256, string Manifest, string Signature);

/// <summary>An Agent's reason for not applying an update: "signature" or "content".</summary>
internal sealed record AgentUpdateProblem(string? Reason);

internal sealed record HubUpdateState(bool UpdaterInstalled, bool Pending, string? ResultState, string? ResultVersion, string? Message,
    bool UpdaterOutdated = false);

internal sealed record HubUpdateRequest(string Version, string Zip, string Sha256, string RequestedUtc, string Manifest, string Signature);

internal sealed record HubUpdateResult(string State, string? Version, string? Message, string? FinishedUtc, string? Request = null);

/// <summary>
/// Looks for a newer published release on GitHub and hands the Agent package to computers an administrator queued for update.
/// A release is only used when its manifest carries a valid signature, and a file only when it matches that manifest.
/// </summary>
internal sealed class UpdateService(HttpClient http, UpdateOptions options, string dataDirectory, TimeProvider clock, string currentVersion,
    string? installDirectory = null, IReadOnlyList<string>? releaseKeys = null)
{
    private const string ApiHost = "api.github.com";
    private readonly object _gate = new();
    private static readonly TimeSpan AskInterval = TimeSpan.FromMinutes(5);
    private readonly IReadOnlyList<string> _releaseKeys = releaseKeys ?? SignedRelease.Keys;
    /// <summary>Queued computers, each with the time it was queued or last asked for its update.</summary>
    private readonly Dictionary<string, DateTimeOffset> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _refused = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _download = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset SentUtc, string Version)> _delivered = new(StringComparer.OrdinalIgnoreCase);
    private Release? _latest;
    private DateTimeOffset? _checkedUtc;
    private string? _error;

    public string CurrentVersion { get; } = currentVersion;
    public bool Enabled => options.Enabled;

    public string? LatestVersion
    {
        get { lock (_gate) return _latest?.Version; }
    }

    public UpdateInfo Info
    {
        get
        {
            lock (_gate)
            {
                var latestVersion = _latest?.Version;
                var available = latestVersion is not null && IsNewer(latestVersion, CurrentVersion);
                var now = clock.GetUtcNow();
                var currentDelivered = latestVersion is null ? [] : _delivered.Where(pair => pair.Value.Version == latestVersion).ToArray();
                return new UpdateInfo(CurrentVersion, latestVersion, available, _checkedUtc, _error,
                    [.. _queued.Keys.Order(StringComparer.OrdinalIgnoreCase)], options.Enabled,
                    [.. currentDelivered.Where(pair => now - pair.Value.SentUtc < TimeSpan.FromMinutes(10)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase)],
                    // Sent more than ten minutes ago for the current release: if the Agent still reports an older version the update did not finish.
                    currentDelivered.Where(pair => now - pair.Value.SentUtc >= TimeSpan.FromMinutes(10) && now - pair.Value.SentUtc < TimeSpan.FromDays(1))
                        .ToDictionary(pair => pair.Key, pair => pair.Value.SentUtc.ToString("o"), StringComparer.OrdinalIgnoreCase),
                    // An Agent asks every minute, so one that has not asked is off or has Agent:AllowRemoteUpdates set to false.
                    [.. _queued.Where(pair => now - pair.Value >= AskInterval).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase)],
                    new Dictionary<string, string>(_refused, StringComparer.OrdinalIgnoreCase));
            }
        }
    }

    public bool Queue(string hostname)
    {
        lock (_gate)
        {
            // Whether a computer needs the release depends on that Agent's own version (the caller checks it), not on this Hub's.
            if (_latest is null)
                return false;
            _queued[hostname] = clock.GetUtcNow();
            _delivered.Remove(hostname);
            _refused.Remove(hostname);
            return true;
        }
    }

    public void Unqueue(string hostname)
    {
        lock (_gate)
            _queued.Remove(hostname);
    }

    /// <summary>An Agent has taken the package: until it reports the new version it counts as installing for a few minutes.</summary>
    public void MarkDelivered(string hostname)
    {
        lock (_gate)
        {
            if (_latest is not null)
                _delivered[hostname] = (clock.GetUtcNow(), _latest.Version);
        }
    }

    /// <summary>An Agent did not accept what this Hub sent. It is not offered again until an administrator asks for it.</summary>
    public bool MarkRefused(string hostname, string? reason)
    {
        if (reason is not ("signature" or "content"))
            return false;
        lock (_gate)
        {
            // Both must run: an Agent refuses an offer while it is queued and a package after it was delivered.
            if (!(_queued.Remove(hostname) | _delivered.Remove(hostname)))
                return false;
            _refused[hostname] = reason;
            return true;
        }
    }

    public async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{ApiHost}/repos/{options.Repository}/releases/latest");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var release = Parse(body);
            var problem = release is null ? "No published release was found." : await VerifyAsync(release, cancellationToken);
            lock (_gate)
            {
                var next = problem is null ? release : null;
                if (next is not null && !string.Equals(_latest?.Version, next.Version, StringComparison.OrdinalIgnoreCase))
                {
                    // Delivery and refusal state belongs to the previous release, not a newly published one.
                    _delivered.Clear();
                    _refused.Clear();
                }
                _latest = next;
                _error = problem;
                _checkedUtc = clock.GetUtcNow();
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            lock (_gate)
            {
                _error = "Could not check for updates.";
                _checkedUtc = clock.GetUtcNow();
            }
        }
    }

    /// <summary>Fetches the signed manifest of a release and keeps it when it can be trusted. Null on success, otherwise a sentence for the administrator.</summary>
    private async Task<string?> VerifyAsync(Release release, CancellationToken cancellationToken)
    {
        if (_releaseKeys.Count == 0)
            return "This build of ServerPulse has no release keys, so it cannot accept any update.";
        if (release.Url(SignedRelease.ManifestName) is not { } manifestUrl || release.Url(SignedRelease.SignatureName) is not { } signatureUrl)
            return "The newest release is not signed, so nothing is installed from it.";
        var bytes = await DownloadSmallAsync(manifestUrl, cancellationToken);
        var signature = await DownloadSmallAsync(signatureUrl, cancellationToken) is { } text ? Encoding.ASCII.GetString(text).Trim() : null;
        if (SignedRelease.Open(bytes, signature, _releaseKeys) is not { } manifest)
            return "The signature of the newest release is not valid, so nothing is installed from it. Someone may have changed the release.";
        // Without this an old signed manifest could be attached to a release that claims to be newer.
        if (manifest.Version != release.Version || manifest.File("Agent") is null || release.Url(manifest.File("Agent")!.Name) is null)
            return "The newest release does not match its signed manifest, so nothing is installed from it. Someone may have changed the release.";
        release.Manifest = manifest;
        release.ManifestBase64 = Convert.ToBase64String(bytes!);
        release.Signature = signature!;
        return null;
    }

    private async Task<byte[]?> DownloadSmallAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[SignedRelease.MaxManifestBytes + 1];
        var length = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return length <= SignedRelease.MaxManifestBytes ? buffer[..length] : null;
    }

    /// <summary>The verified package for a queued computer, or null when none is queued or the package cannot be trusted.</summary>
    public async Task<(AgentUpdateOffer Offer, string Path)?> GetOfferAsync(string hostname, CancellationToken cancellationToken)
    {
        Release release;
        lock (_gate)
        {
            if (!_queued.ContainsKey(hostname))
                return null;
            _queued[hostname] = clock.GetUtcNow();
            if (_latest is null)
                return null;
            release = _latest;
        }

        await _download.WaitAsync(cancellationToken);
        try
        {
            var path = await DownloadVerifiedAsync(release, "Agent", cancellationToken);
            return path is null ? null : (new AgentUpdateOffer(release.Version, release.Manifest!.File("Agent")!.Sha256.ToLowerInvariant(), release.ManifestBase64, release.Signature), path);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException)
        {
            lock (_gate)
                _error = "Could not download the Agent package.";
            return null;
        }
        finally
        {
            _download.Release();
        }
    }

    /// <summary>The verified Agent setup wizard of the newest release, or null when there is none or it cannot be fetched.</summary>
    public async Task<(string Version, string Path)?> GetAgentSetupAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled)
            return null;
        // Right after a start the daily check has not run yet.
        if (LatestVersion is null)
            await CheckAsync(cancellationToken);
        Release? release;
        lock (_gate)
            release = _latest;
        if (release is null)
            return null;

        await _download.WaitAsync(cancellationToken);
        try
        {
            return await DownloadVerifiedAsync(release, "AgentSetup", cancellationToken) is { } path ? (release.Version, path) : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            _download.Release();
        }
    }

    private string UpdatesFolder => Path.Combine(dataDirectory, "updates");

    /// <summary>Downloads the file of one component into data\updates, or returns the copy already there when it still matches. Null when it is missing or cannot be trusted.</summary>
    private async Task<string?> DownloadVerifiedAsync(Release release, string component, CancellationToken cancellationToken)
    {
        if (release.Manifest?.File(component) is not { } file || release.Url(file.Name) is not { } url)
            return null;
        var sha256 = file.Sha256.ToLowerInvariant();
        Directory.CreateDirectory(UpdatesFolder);
        var path = Path.Combine(UpdatesFolder, file.Name);
        if (File.Exists(path) && await HashAsync(path, cancellationToken) == sha256)
            return path;

        var temporary = path + ".download";
        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > options.MaxPackageBytes)
                return null;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var target = File.Create(temporary);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > options.MaxPackageBytes)
                    return null;
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }

        if (await HashAsync(temporary, cancellationToken) != sha256)
        {
            File.Delete(temporary);
            lock (_gate)
                _error = "The downloaded package does not match the signed manifest, so it was discarded.";
            return null;
        }
        File.Move(temporary, path, overwrite: true);
        return path;
    }

    // The updater runs as SYSTEM and never writes to the data folder, which this account controls. What it has to say is in the install
    // folder, where this account can only read. The files in the data folder are from updaters before 3.6 and are only looked at.
    private const int UpdaterVersion = 2;
    private string InstallDirectory => installDirectory ?? AppContext.BaseDirectory;
    private string UpdaterMarker => Path.Combine(InstallDirectory, "hub-updater.txt");
    private string ResultFile => Path.Combine(InstallDirectory, "hub-update.result.json");
    private string OldUpdaterMarker => Path.Combine(UpdatesFolder, "updater-installed.txt");
    private string OldResultFile => Path.Combine(UpdatesFolder, "hub-update.result.json");
    private string RequestFile => Path.Combine(UpdatesFolder, "hub-update.request.json");

    private bool UpdaterInstalled
    {
        get
        {
            try { return File.Exists(UpdaterMarker) && int.TryParse(File.ReadAllText(UpdaterMarker), out var version) && version >= UpdaterVersion; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private HubUpdateResult? ReadResult()
    {
        try
        {
            var path = File.Exists(ResultFile) ? ResultFile : OldResultFile;
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), UpdateJson.Default.HubUpdateResult) : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The updater leaves the request in place and names the one it handled by the SHA-256 of its content. It ignores a request after an hour.</summary>
    private bool IsPending(HubUpdateResult? result)
    {
        try
        {
            var request = new FileInfo(RequestFile);
            if (!request.Exists || clock.GetUtcNow() - request.LastWriteTimeUtc > TimeSpan.FromHours(1))
                return false;
            return result?.State == "working" || result?.Request != Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(RequestFile)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>What the Manage page shows about updating this Hub: whether the SYSTEM-side updater exists, a pending request and the last outcome.</summary>
    public HubUpdateState HubUpdate
    {
        get
        {
            var result = ReadResult();
            var pending = IsPending(result);
            // A success is shown for a day, and only while it is the version that runs; a failure stays until the next attempt or until
            // that version runs after all.
            var stale = result is { State: "ok" } && (result.Version != CurrentVersion
                || !DateTimeOffset.TryParse(result.FinishedUtc, out var finished) || clock.GetUtcNow() - finished > TimeSpan.FromDays(1))
                || result is { State: "working" } || result?.State != "ok" && result?.Version == CurrentVersion;
            if (stale || pending)
                result = null;
            var installed = UpdaterInstalled;
            return new HubUpdateState(installed, pending, result?.State, result?.Version, result?.Message, !installed && File.Exists(OldUpdaterMarker));
        }
    }

    /// <summary>Downloads and checks the Hub package and leaves a request for the Hub Updater task. Null on success, otherwise a sentence for the administrator.</summary>
    public async Task<string?> RequestHubUpdateAsync(CancellationToken cancellationToken)
    {
        Release release;
        lock (_gate)
        {
            if (_latest is null || !IsNewer(_latest.Version, CurrentVersion))
                return "No newer version is available.";
            release = _latest;
        }
        if (release.Manifest?.File("Hub") is not { } package || release.Url(package.Name) is null)
            return "That release has no verifiable Hub package. Use the Hub setup wizard.";
        if (!UpdaterInstalled)
            return "This Hub has no updater yet. Run the Hub setup of this version once (it installs the updater), then use this button next time.";
        if (IsPending(ReadResult()))
            return "An update is already waiting to be applied.";

        await _download.WaitAsync(cancellationToken);
        try
        {
            var path = await DownloadVerifiedAsync(release, "Hub", cancellationToken);
            if (path is null)
                return _error ?? "The Hub package could not be downloaded.";
            RemoveOldUpdaterFiles();
            var request = new HubUpdateRequest(release.Version, path, package.Sha256.ToLowerInvariant(), clock.GetUtcNow().ToString("o"), release.ManifestBase64, release.Signature);
            // Moved into place, so the updater never reads half a request.
            await File.WriteAllTextAsync(RequestFile + ".tmp", JsonSerializer.Serialize(request, UpdateJson.Default.HubUpdateRequest), cancellationToken);
            File.Move(RequestFile + ".tmp", RequestFile, overwrite: true);
            File.SetLastWriteTimeUtc(RequestFile, clock.GetUtcNow().UtcDateTime);
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            return "Could not prepare the Hub package.";
        }
        finally
        {
            _download.Release();
        }
    }

    private void RemoveOldUpdaterFiles()
    {
        File.Delete(OldResultFile);
        foreach (var folder in new[] { "hub-backup", "hub-staging" }.Select(name => Path.Combine(UpdatesFolder, name)).Where(Directory.Exists))
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    public static bool IsNewer(string candidate, string current) =>
        Version.TryParse(candidate, out var next) && Version.TryParse(current, out var now) && next > now;

    /// <summary>Reads a GitHub release document. Null for drafts, pre-releases and tags that are not a version. Nothing in it is trusted yet.</summary>
    internal static Release? Parse(string json)
    {
        var document = JsonSerializer.Deserialize(json, UpdateJson.Default.GitHubRelease);
        if (document is null || document.Draft || document.Prerelease || document.TagName is not { } tag)
            return null;
        var version = tag.TrimStart('v');
        return Version.TryParse(version, out _) ? new Release(version, document.Assets ?? []) : null;
    }

    private static bool IsGitHubDownload(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host == "github.com";

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    internal sealed record Release(string Version, GitHubAsset[] Assets)
    {
        /// <summary>Set once its signature was checked, together with the two texts that are passed on.</summary>
        public ReleaseManifest? Manifest { get; set; }
        public string ManifestBase64 { get; set; } = "";
        public string Signature { get; set; } = "";

        public string? Url(string name) =>
            Assets.FirstOrDefault(asset => asset.Name == name)?.Url is { } url && IsGitHubDownload(url) ? url : null;
    }
}

internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("assets")] public GitHubAsset[]? Assets { get; set; }
}

internal sealed class GitHubAsset
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("browser_download_url")] public string? Url { get; set; }
}

[JsonSerializable(typeof(GitHubRelease))]
[JsonSerializable(typeof(HubUpdateRequest))]
[JsonSerializable(typeof(HubUpdateResult))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
internal sealed partial class UpdateJson : JsonSerializerContext;

internal sealed class UpdateCheckWorker(UpdateService updates, UpdateOptions options) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
            return;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            using var timer = new PeriodicTimer(TimeSpan.FromHours(options.CheckHours));
            do
                await updates.CheckAsync(stoppingToken);
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
