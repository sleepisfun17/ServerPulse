using System.Threading.Channels;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class SamplingWorker(
    AgentSettings settings,
    WindowsMetrics metrics,
    RoleSnapshots roles,
    Channel<MetricSample> outgoing,
    ILogger<SamplingWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.SampleIntervalSeconds));
        do
        {
            outgoing.Writer.TryWrite(metrics.Collect(roles));
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
