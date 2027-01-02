using System.Net;
using ServerPulse.Contracts;

namespace ServerPulse.Agent;

/// <summary>
/// Sends samples in the newest format. An older Hub refuses newer schema versions with 400, and it can hand out a newer Agent before it is
/// updated itself, so the sample steps down (6 → 5 → 4) until accepted. The newest format gets another try every ten minutes.
/// </summary>
internal sealed class SampleSender(Func<MetricSample, CancellationToken, Task<HttpStatusCode>> post, TimeProvider clock, ILogger logger)
{
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);
    private long? _olderHubSince;
    private int? _acceptedVersion;
    private bool _told;

    public async Task<HttpStatusCode> SendAsync(MetricSample sample, CancellationToken cancellationToken)
    {
        if (_olderHubSince is { } since && _acceptedVersion is { } accepted && accepted < sample.SchemaVersion
            && clock.GetElapsedTime(since) < RetryAfter)
        {
            return await post(Downgrade(sample, accepted), cancellationToken);
        }

        var status = await post(sample, cancellationToken);
        if (status != HttpStatusCode.BadRequest)
        {
            if ((int)status is >= 200 and < 300)
            {
                _olderHubSince = null;
                _acceptedVersion = null;
            }
            return status;
        }

        for (var version = sample.SchemaVersion - 1; version >= 4; version--)
        {
            var older = await post(Downgrade(sample, version), cancellationToken);
            if ((int)older is >= 200 and < 300)
            {
                _olderHubSince = clock.GetTimestamp();
                _acceptedVersion = version;
                if (!_told)
                    logger.LogInformation("The Hub is older than this Agent (using schema version {Version}). Update the Hub.", version);
                _told = true;
                return older;
            }
            if (older != HttpStatusCode.BadRequest)
                return older;
        }

        return status;
    }

    private static MetricSample Downgrade(MetricSample sample, int version) => version switch
    {
        5 => MetricJson.ToVersionFive(sample),
        4 => MetricJson.ToVersionFour(sample),
        _ => sample
    };
}
