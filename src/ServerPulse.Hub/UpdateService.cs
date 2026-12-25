using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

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
    string[] Queued, bool Enabled, string[]? Installing = null, Dictionary<string, string>? Stalled = null);

internal sealed record AgentUpdateOffer(string Version, string Sha256);

internal sealed record HubUpdateState(bool UpdaterInstalled, bool Pending, string? ResultState, string? ResultVersion, string? Message,
    bool UpdaterOutdated = false);

internal sealed record HubUpdateRequest(string Version, string Zip, string Sha256, string RequestedUtc);

internal sealed record HubUpdateResult(string State, string? Version, string? Message, string? FinishedUtc, string? Request = null);

/// <summary>
/// Looks for a newer published release on GitHub and hands the Agent package to computers an administrator queued for update.
/// The package is only ever used after its SHA-256 matches the release's SHA256SUMS.txt.
/// </summary>
internal sealed class UpdateService(HttpClient http, UpdateOptions options, string dataDirectory, TimeProvider clock, string currentVersion,
    string? installDirectory = null)
{
    private const string ApiHost = "api.github.com";
    private readonly object _gate = new();
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _download = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _delivered = new(StringComparer.OrdinalIgnoreCase);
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
                var available = _latest is not null && IsNewer(_latest.Version, CurrentVersion);
                return new UpdateInfo(CurrentVersion, _latest?.Version, available, _checkedUtc, _error,
                    [.. _queued.Order(StringComparer.OrdinalIgnoreCase)], options.Enabled,
                    [.. _delivered.Where(pair => clock.GetUtcNow() - pair.Value < TimeSpan.FromMinutes(10)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase)],
                    // Sent more than ten minutes ago: if the Agent still reports an older version the update did not finish.
                    _delivered.Where(pair => clock.GetUtcNow() - pair.Value >= TimeSpan.FromMinutes(10) && clock.GetUtcNow() - pair.Value < TimeSpan.FromDays(1))
                        .ToDictionary(pair => pair.Key, pair => pair.Value.ToString("o"), StringComparer.OrdinalIgnoreCase));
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
            _queued.Add(hostname);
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
            _delivered[hostname] = clock.GetUtcNow();
    }

    public bool IsQueued(string hostname)
    {
        lock (_gate)
            return _queued.Contains(hostname);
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
            if (release is not null)
            {
                var sums = await http.GetStringAsync(release.SumsUrl, cancellationToken);
                if (FindHash(sums, release.PackageName) is { } hash)
                {
                    release.Sha256 = hash;
                    release.HubSha256 = FindHash(sums, release.HubName);
                    release.SetupSha256 = FindHash(sums, release.SetupName);
                }
                else
                    release = null;
            }
            lock (_gate)
            {
                _latest = release;
                var tag = JsonSerializer.Deserialize(body, UpdateJson.Default.GitHubRelease)?.TagName;
                _error = release is not null ? null
                    : tag is null ? "No published release was found."
                    : $"The latest release ({tag}) cannot be installed from the Hub because it has no checksum file. Use its setup wizard.";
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

    /// <summary>The verified package for a queued computer, or null when none is queued or the package cannot be trusted.</summary>
    public async Task<(AgentUpdateOffer Offer, string Path)?> GetOfferAsync(string hostname, CancellationToken cancellationToken)
    {
        Release release;
        lock (_gate)
        {
            if (!_queued.Contains(hostname) || _latest is null)
                return null;
            release = _latest;
        }

        await _download.WaitAsync(cancellationToken);
        try
        {
            var path = await DownloadVerifiedAsync(release.PackageUrl, $"ServerPulse-Agent-{release.Version}-win-x64.zip", release.Sha256, cancellationToken);
            return path is null ? null : (new AgentUpdateOffer(release.Version, release.Sha256), path);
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
        if (release?.SetupUrl is not { } url || release.SetupSha256 is not { } hash)
            return null;

        await _download.WaitAsync(cancellationToken);
        try
        {
            return await DownloadVerifiedAsync(url, release.SetupName, hash, cancellationToken) is { } path ? (release.Version, path) : null;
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

    /// <summary>Downloads a release asset into data\updates, or returns the copy already there when it still matches. Null when it cannot be trusted.</summary>
    private async Task<string?> DownloadVerifiedAsync(string url, string fileName, string sha256, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(UpdatesFolder);
        var path = Path.Combine(UpdatesFolder, fileName);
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
                _error = "The downloaded package did not match its published checksum, so it was discarded.";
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
        if (release.HubUrl is null || release.HubSha256 is null)
            return "That release has no verifiable Hub package. Use the Hub setup wizard.";
        if (!UpdaterInstalled)
            return "This Hub has no updater yet. Run the Hub setup of this version once (it installs the updater), then use this button next time.";
        if (IsPending(ReadResult()))
            return "An update is already waiting to be applied.";

        await _download.WaitAsync(cancellationToken);
        try
        {
            var path = await DownloadVerifiedAsync(release.HubUrl, release.HubName, release.HubSha256, cancellationToken);
            if (path is null)
                return _error ?? "The Hub package could not be downloaded.";
            RemoveOldUpdaterFiles();
            var request = new HubUpdateRequest(release.Version, path, release.HubSha256, clock.GetUtcNow().ToString("o"));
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

    /// <summary>Reads a GitHub release document. Null for drafts, pre-releases and releases without a verifiable Agent zip.</summary>
    internal static Release? Parse(string json)
    {
        var document = JsonSerializer.Deserialize(json, UpdateJson.Default.GitHubRelease);
        if (document is null || document.Draft || document.Prerelease || document.TagName is not { } tag)
            return null;
        var version = tag.TrimStart('v');
        if (!Version.TryParse(version, out _))
            return null;
        var zipName = $"ServerPulse-Agent-{version}-win-x64.zip";
        var zip = document.Assets?.FirstOrDefault(asset => asset.Name == zipName);
        var sums = document.Assets?.FirstOrDefault(asset => asset.Name == "SHA256SUMS.txt");
        if (zip?.Url is not { } zipUrl || sums?.Url is not { } sumsUrl || !IsGitHubDownload(zipUrl) || !IsGitHubDownload(sumsUrl))
            return null;
        var hubName = $"ServerPulse-Hub-{version}-win-x64.zip";
        var hub = document.Assets?.FirstOrDefault(asset => asset.Name == hubName);
        var setupName = $"ServerPulse-Agent-Setup-{version}.exe";
        var setup = document.Assets?.FirstOrDefault(asset => asset.Name == setupName);
        return new Release(version, zipUrl, sumsUrl, zipName)
        {
            HubUrl = hub?.Url is { } hubUrl && IsGitHubDownload(hubUrl) ? hubUrl : null,
            HubName = hubName,
            SetupUrl = setup?.Url is { } setupUrl && IsGitHubDownload(setupUrl) ? setupUrl : null,
            SetupName = setupName
        };
    }

    private static bool IsGitHubDownload(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host == "github.com";

    internal static string? FindHash(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == fileName && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
                return parts[0].ToLowerInvariant();
        }
        return null;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
    }

    internal sealed record Release(string Version, string PackageUrl, string SumsUrl, string PackageName)
    {
        public string Sha256 { get; set; } = "";
        public string? HubUrl { get; init; }
        public string HubName { get; init; } = "";
        public string? HubSha256 { get; set; }
        public string? SetupUrl { get; init; }
        public string SetupName { get; init; } = "";
        public string? SetupSha256 { get; set; }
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
