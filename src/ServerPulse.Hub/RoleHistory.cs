using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal sealed class RoleHistoryObservations
{
    private DateTimeOffset? _hyperVSampledAt;
    private DateTimeOffset? _sqlSampledAt;
    private DateTimeOffset? _fileServerSampledAt;
    private long? _uptimeSeconds;

    public RoleObservations Capture(MetricSample sample, DateTimeOffset receivedAt, long timestamp)
    {
        if (sample.UptimeSeconds < _uptimeSeconds)
        {
            _hyperVSampledAt = null;
            _sqlSampledAt = null;
            _fileServerSampledAt = null;
        }
        _uptimeSeconds = sample.UptimeSeconds;

        RoleObservation<HyperVHistoryPoint>? hyperV = null;
        if (sample.HyperV is { SampledAtUtc: { } hyperVAt } hyperVMetrics && IsNew(hyperVAt, ref _hyperVSampledAt))
            hyperV = new(new HyperVHistoryPoint(receivedAt, hyperVAt, hyperVMetrics.Vms), timestamp);

        RoleObservation<SqlHistoryPoint>? sql = null;
        if (sample.Sql is { SampledAtUtc: { } sqlAt } sqlMetrics && IsNew(sqlAt, ref _sqlSampledAt))
            sql = new(new SqlHistoryPoint(receivedAt, sqlAt, sqlMetrics.UserConnections), timestamp);

        RoleObservation<SmbHistoryPoint>? fileServer = null;
        if (sample.FileServer is { SampledAtUtc: { } fileServerAt } fileServerMetrics &&
            IsNew(fileServerAt, ref _fileServerSampledAt))
        {
            fileServer = new(new SmbHistoryPoint(receivedAt, fileServerAt, fileServerMetrics.SmbSessions), timestamp);
        }

        return new RoleObservations(hyperV, sql, fileServer);
    }

    private static bool IsNew(DateTimeOffset sampledAt, ref DateTimeOffset? previous)
    {
        if (sampledAt <= previous)
            return false;
        previous = sampledAt;
        return true;
    }
}

internal sealed record RoleObservation<T>(T Point, long Timestamp);

internal readonly record struct RoleObservations(RoleObservation<HyperVHistoryPoint>? HyperV,
    RoleObservation<SqlHistoryPoint>? Sql, RoleObservation<SmbHistoryPoint>? FileServer)
{
    public RoleObservations MergeFrom(RoleObservations previous) =>
        new(HyperV ?? previous.HyperV, Sql ?? previous.Sql, FileServer ?? previous.FileServer);
}

internal sealed record HyperVHistoryPoint(DateTimeOffset ReceivedAtUtc, DateTimeOffset SampledAtUtc, VmMetrics[]? Vms);

internal sealed record SqlHistoryPoint(DateTimeOffset ReceivedAtUtc, DateTimeOffset SampledAtUtc, long? UserConnections);

internal sealed record SmbHistoryPoint(DateTimeOffset ReceivedAtUtc, DateTimeOffset SampledAtUtc, long? SmbSessions);

internal sealed record RoleHistoryResponse(string Hostname, HyperVHistoryPoint[] HyperV, SqlHistoryPoint[] Sql,
    SmbHistoryPoint[] FileServer);
