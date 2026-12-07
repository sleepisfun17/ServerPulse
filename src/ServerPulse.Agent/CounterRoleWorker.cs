using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class CounterRoleWorker(
    AgentSettings settings,
    RoleSnapshots roles,
    ILogger<CounterRoleWorker> logger) : AgentWorker(logger)
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var query = new PdhQuery(Logger);
        PdhCounter? connections = null;
        PdhCounter? totalMemory = null;
        PdhCounter? cacheRatio = null;
        if (settings.EnableSqlMetrics)
        {
            var instance = settings.SqlInstanceName.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
                ? "SQLServer" : $"MSSQL${settings.SqlInstanceName}";
            connections = query.Add($@"\{instance}:General Statistics\User Connections", CounterKind.Integer);
            totalMemory = query.Add($@"\{instance}:Memory Manager\Total Server Memory (KB)", CounterKind.Integer);
            cacheRatio = query.Add($@"\{instance}:Buffer Manager\Buffer cache hit ratio", CounterKind.Percent);
        }

        var smbSessions = settings.EnableFileServerMetrics
            ? query.Add(@"\Server\Server Sessions", CounterKind.Integer) : null;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(settings.RoleIntervalSeconds));
        do
        {
            query.Collect();
            var sampledAt = DateTimeOffset.UtcNow;
            if (settings.EnableSqlMetrics)
            {
                var users = connections?.Integer;
                var memoryKb = totalMemory?.Integer;
                var hitPercent = cacheRatio?.Value;
                var status = (users, memoryKb, hitPercent) switch
                {
                    (null, null, null) => "unavailable",
                    (not null, not null, not null) => "ok",
                    _ => "partial"
                };
                var diagnostics = new CollectionDiagnostics();
                ReportCounter(diagnostics, "sql.userConnections", connections, sampledAt);
                ReportCounter(diagnostics, "sql.totalServerMemoryKb", totalMemory, sampledAt);
                ReportCounter(diagnostics, "sql.bufferCacheHitRatioPercent", cacheRatio, sampledAt);
                roles.Publish(new SqlMetrics(sampledAt, status, settings.SqlInstanceName, users, memoryKb, hitPercent),
                    diagnostics.ToArray());
            }

            if (smbSessions is not null)
            {
                var count = smbSessions.Integer;
                var diagnostics = new CollectionDiagnostics();
                ReportCounter(diagnostics, "fileServer.smbSessions", smbSessions, sampledAt);
                roles.Publish(new FileServerMetrics(sampledAt, count is null ? "unavailable" : "ok", count),
                    diagnostics.ToArray());
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static void ReportCounter(CollectionDiagnostics diagnostics, string metric, PdhCounter? counter,
        DateTimeOffset sampledAt)
    {
        if (counter?.MissingReason is { } reason)
            diagnostics.Report(metric, null, reason, sampledAt);
    }
}
