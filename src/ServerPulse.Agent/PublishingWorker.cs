using System.Net.Http.Json;
using System.Threading.Channels;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class PublishingWorker(
    AgentSettings settings,
    HubEndpoints endpoint,
    Channel<MetricSample> outgoing,
    ILogger<PublishingWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var client = HubClient.Create(settings.ApiKey, settings.CertificatePin);

        var sender = new SampleSender(async (sample, cancellationToken) =>
        {
            using var body = JsonContent.Create(sample, MetricJsonContext.Default.MetricSample);
            using var response = await client.PostAsync(endpoint.IngestUrl, body, cancellationToken);
            return response.StatusCode;
        }, TimeProvider.System, Logger);

        string? lastFailure = null;
        await foreach (var sample in outgoing.Reader.ReadAllAsync(stoppingToken))
        {
            string? failure;
            try
            {
                var status = (int)await sender.SendAsync(sample, stoppingToken);
                failure = status is >= 200 and < 300 ? null : $"HTTP {status}";
            }
            catch (HttpRequestException exception)
            {
                failure = exception.HttpRequestError.ToString();
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                failure = "request timeout";
            }

            if (failure != lastFailure)
            {
                if (failure is null)
                    Logger.LogInformation("Hub ingestion recovered.");
                else
                    Logger.LogWarning("Could not push metrics to the Hub ({Reason}).", failure);
                lastFailure = failure;
            }
        }
    }
}
