using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace ServerPulse.Hub;

internal interface IAlertNotifier
{
    // Called on the ingest path, so implementations must return without waiting.
    void Enqueue(AlertTransition transition);
}

internal sealed class NoAlertNotifier : IAlertNotifier
{
    public static readonly NoAlertNotifier Instance = new();

    public void Enqueue(AlertTransition transition)
    {
    }
}

// The webhook URL is a secret: keep it out of log messages.
internal sealed class DiscordNotifier(Uri webhook, HttpMessageHandler handler, TimeProvider clock,
    ILogger<DiscordNotifier> logger, TimeSpan? batchWindow = null, TimeSpan? retryDelay = null)
    : RecoverableHubWorker(logger), IAlertNotifier
{
    private const int QueueCapacity = 256;
    private const int MaxEmbeds = 10;
    private const int MaxAttempts = 4;
    private const int Red = 0xD64545;
    private const int Green = 0x2E9E5B;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _batchWindow = batchWindow ?? TimeSpan.FromSeconds(5);
    private readonly TimeSpan _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
    private readonly HttpClient _client = new(handler) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Channel<AlertTransition> _queue = Channel.CreateBounded<AlertTransition>(
        new BoundedChannelOptions(QueueCapacity) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private string? _lastFailure;

    public static Uri? ParseWebhookUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        const string path = "/api/webhooks/";
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.Host is not ("discord.com" or "discordapp.com") || !url.IsDefaultPort || url.UserInfo.Length > 0 ||
            !url.AbsolutePath.StartsWith(path, StringComparison.Ordinal) || url.AbsolutePath.Length == path.Length)
        {
            throw new InvalidOperationException(
                "Hub:Notifications:DiscordWebhookUrl must be an https://discord.com/api/webhooks/ URL.");
        }

        return url;
    }

    public void Enqueue(AlertTransition transition) => _queue.Writer.TryWrite(transition);

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }

    protected override async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        while (await _queue.Reader.WaitToReadAsync(stoppingToken))
        {
            await Task.Delay(_batchWindow, clock, stoppingToken);

            // Take only what is queued now so that a steady stream of alerts still waits for the next window.
            var pending = new List<AlertTransition>();
            while (pending.Count < QueueCapacity && _queue.Reader.TryRead(out var transition))
                pending.Add(transition);

            foreach (var batch in pending.Chunk(MaxEmbeds))
                await SendAsync(new DiscordMessage(batch.Select(ToEmbed).ToArray()), stoppingToken);
        }
    }

    private async Task SendAsync(DiscordMessage message, CancellationToken stoppingToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            string failure;
            TimeSpan? wait = _retryDelay * attempt;
            try
            {
                using var body = JsonContent.Create(message, DiscordJsonContext.Default.DiscordMessage);
                using var response = await _client.PostAsync(webhook, body, stoppingToken);
                if (response.IsSuccessStatusCode)
                {
                    if (_lastFailure is not null)
                        logger.LogInformation("Discord notifications recovered.");
                    _lastFailure = null;
                    return;
                }

                failure = $"HTTP {(int)response.StatusCode}";
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    wait = await ReadRetryAfterAsync(response, stoppingToken) ?? wait;
                else if ((int)response.StatusCode < 500)
                    wait = null;
            }
            catch (HttpRequestException exception)
            {
                failure = exception.HttpRequestError.ToString();
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                failure = "request timeout";
            }

            if (failure != _lastFailure)
            {
                logger.LogWarning("Could not send alerts to Discord ({Reason}).", failure);
                _lastFailure = failure;
            }

            if (wait is not { } delay || attempt == MaxAttempts)
                return;
            await Task.Delay(delay, clock, stoppingToken);
        }
    }

    private static async Task<TimeSpan?> ReadRetryAfterAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        double? seconds = null;
        try
        {
            var limit = await response.Content.ReadFromJsonAsync(DiscordJsonContext.Default.DiscordRateLimit,
                cancellationToken);
            seconds = limit?.RetryAfter;
        }
        catch (JsonException)
        {
            // A proxy can answer 429 with a non-JSON body; fall back to the header.
        }

        seconds ??= response.Headers.RetryAfter?.Delta?.TotalSeconds;
        return seconds is { } value && value >= 0
            ? TimeSpan.FromSeconds(Math.Min(value, MaxRetryAfter.TotalSeconds))
            : null;
    }

    private static DiscordEmbed ToEmbed(AlertTransition transition)
    {
        var alert = transition.Alert;
        var name = alert.Type switch
        {
            "nodeOffline" => "Offline",
            "highCpu" => "High CPU",
            "highMemory" => "High memory",
            "driveCapacity" => "Drive capacity",
            "serviceStopped" => "Service stopped",
            "cpuTemperature" => "High CPU temperature",
            "gpuTemperature" => "High GPU temperature",
            "driveTemperature" => "High drive temperature",
            "driveHealth" => "Drive health problem",
            "driveWear" => "Drive wear high",
            "pingDown" => "Not answering",
            "connectFailing" => "New connections failing",
            "connectOccasional" => "Occasional connection drops",
            _ => alert.Type
        };
        var title = $"{transition.Name ?? alert.Hostname}: {name} {transition.Action}";
        return new DiscordEmbed(title.Length <= 256 ? title : title[..256],
            transition.Action == "raised" ? Red : Green,
            [
                new DiscordField("Subject", alert.Subject ?? "node", true),
                new DiscordField("Time",
                    transition.OccurredAtUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture),
                    true),
                .. alert.Cause is { } cause ? new[] { new DiscordField("Likely cause", ConnectCause.Describe(cause), false) } : []
            ]);
    }
}

internal sealed record DiscordMessage(DiscordEmbed[] Embeds);

internal sealed record DiscordEmbed(string Title, int Color, DiscordField[] Fields);

internal sealed record DiscordField(string Name, string Value, bool Inline);

internal sealed record DiscordRateLimit([property: JsonPropertyName("retry_after")] double? RetryAfter);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DiscordMessage))]
[JsonSerializable(typeof(DiscordRateLimit))]
internal sealed partial class DiscordJsonContext : JsonSerializerContext;
