using System.Net;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>
/// Sends samples in the newest format. A Hub from before schema version 5 refuses that, and it can hand out a newer Agent before it is
/// updated itself, so the sample then goes out again in version 4. The newest format gets another try every ten minutes.
/// </summary>
internal sealed class SampleSender(Func<MetricSample, CancellationToken, Task<HttpStatusCode>> post, TimeProvider clock, ILogger logger)
{
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);
    private long? _olderHubSince;
    private bool _told;

    public async Task<HttpStatusCode> SendAsync(MetricSample sample, CancellationToken cancellationToken)
    {
        if (_olderHubSince is { } since && clock.GetElapsedTime(since) < RetryAfter)
            return await post(MetricJson.ToVersionFour(sample), cancellationToken);

        var status = await post(sample, cancellationToken);
        if (status != HttpStatusCode.BadRequest)
        {
            if ((int)status is >= 200 and < 300)
                _olderHubSince = null;
            return status;
        }
        var older = await post(MetricJson.ToVersionFour(sample), cancellationToken);
        if ((int)older is >= 200 and < 300)
        {
            _olderHubSince = clock.GetTimestamp();
            if (!_told)
                logger.LogInformation("The Hub is older than this Agent, so processor power is not sent. Update the Hub.");
            _told = true;
        }
        return older;
    }
}
