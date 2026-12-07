using ServerPulse.Contracts;

namespace ServerPulse.Agent;

internal sealed class RoleSnapshots(AgentSettings settings)
{
    private ModuleReading<HyperVMetrics>? hyperV = settings.EnableHyperV
        ? new(new HyperVMetrics(null, "warmingUp", null), []) : null;
    private ModuleReading<SqlMetrics>? sql = settings.EnableSqlMetrics
        ? new(new SqlMetrics(null, "warmingUp", settings.SqlInstanceName, null, null, null), []) : null;
    private ModuleReading<FileServerMetrics>? fileServer = settings.EnableFileServerMetrics
        ? new(new FileServerMetrics(null, "warmingUp", null), []) : null;
    private ModuleReading<ThermalMetrics>? thermal = settings.EnableThermalMetrics
        ? new(new ThermalMetrics(null, "warmingUp", null), []) : null;

    public (HyperVMetrics? HyperV, SqlMetrics? Sql, FileServerMetrics? FileServer, ThermalMetrics? Thermal)
        Read(CollectionDiagnostics diagnostics)
    {
        return (ReadModule(Volatile.Read(ref hyperV), diagnostics), ReadModule(Volatile.Read(ref sql), diagnostics),
            ReadModule(Volatile.Read(ref fileServer), diagnostics), ReadModule(Volatile.Read(ref thermal), diagnostics));
    }

    public void Publish(HyperVMetrics metrics, MetricDiagnostic[] diagnostics) =>
        Volatile.Write(ref hyperV, new(metrics, diagnostics));

    public void Publish(SqlMetrics metrics, MetricDiagnostic[] diagnostics) =>
        Volatile.Write(ref sql, new(metrics, diagnostics));

    public void Publish(FileServerMetrics metrics, MetricDiagnostic[] diagnostics) =>
        Volatile.Write(ref fileServer, new(metrics, diagnostics));

    public void Publish(ThermalMetrics metrics, MetricDiagnostic[] diagnostics) =>
        Volatile.Write(ref thermal, new(metrics, diagnostics));

    private static T? ReadModule<T>(ModuleReading<T>? reading, CollectionDiagnostics diagnostics) where T : class
    {
        if (reading is not null)
            diagnostics.AddRange(reading.Diagnostics);
        return reading?.Metrics;
    }

    private sealed record ModuleReading<T>(T Metrics, MetricDiagnostic[] Diagnostics);
}
