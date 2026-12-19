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
    string[] Queued, bool Enabled, string[]? Installing = null);

internal sealed record AgentUpdateOffer(string Version, string Sha256);

/// <summary>
/// Looks for a newer published release on GitHub and hands the Agent package to computers an administrator queued for update.
/// The package is only ever used after its SHA-256 matches the release's SHA256SUMS.txt.
/// </summary>
internal sealed class UpdateService(HttpClient http, UpdateOptions options, string dataDirectory, TimeProvider clock, string currentVersion)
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

    public UpdateInfo Info
    {
        get
        {
            lock (_gate)
            {
                var available = _latest is not null && IsNewer(_latest.Version, CurrentVersion);
                return new UpdateInfo(CurrentVersion, _latest?.Version, available, _checkedUtc, _error,
                    [.. _queued.Order(StringComparer.OrdinalIgnoreCase)], options.Enabled,
                    [.. _delivered.Where(pair => clock.GetUtcNow() - pair.Value < TimeSpan.FromMinutes(10)).Select(pair => pair.Key).Order(StringComparer.OrdinalIgnoreCase)]);
            }
        }
    }

    public bool Queue(string hostname)
    {
        lock (_gate)
        {
            if (_latest is null || !IsNewer(_latest.Version, CurrentVersion))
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
                    release.Sha256 = hash;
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
            if (!_queued.Contains(hostname) || _latest is null || !IsNewer(_latest.Version, CurrentVersion))
                return null;
            release = _latest;
        }

        await _download.WaitAsync(cancellationToken);
        try
        {
            var folder = Path.Combine(dataDirectory, "updates");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"ServerPulse-Agent-{release.Version}-win-x64.zip");
            if (File.Exists(path) && await HashAsync(path, cancellationToken) == release.Sha256)
                return (new AgentUpdateOffer(release.Version, release.Sha256), path);

            var temporary = path + ".download";
            using (var response = await http.GetAsync(release.PackageUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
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

            if (await HashAsync(temporary, cancellationToken) != release.Sha256)
            {
                File.Delete(temporary);
                lock (_gate)
                    _error = "The downloaded package did not match its published checksum, so it was discarded.";
                return null;
            }
            File.Move(temporary, path, overwrite: true);
            return (new AgentUpdateOffer(release.Version, release.Sha256), path);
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
        return new Release(version, zipUrl, sumsUrl, zipName);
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
