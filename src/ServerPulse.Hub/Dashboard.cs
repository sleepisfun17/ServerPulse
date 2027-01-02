using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Features;
using ServerPulse.Contracts;

namespace ServerPulse.Hub;

internal static class Dashboard
{
    public static void MapAssets(WebApplication app)
    {
        MapAsset(app, "/", "index.html", "text/html; charset=utf-8");
        MapAsset(app, "/index.html", "index.html", "text/html; charset=utf-8");
        MapAsset(app, "/dashboard.css", "dashboard.css", "text/css; charset=utf-8");
        MapAsset(app, "/dashboard.js", "dashboard.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/operations.js", "operations.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/alerts.js", "alerts.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/power.js", "power.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/theme.js", "theme.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/access.js", "access.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/prefs.js", "prefs.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/clock.js", "clock.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/i18n.js", "i18n.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/ping.js", "ping.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/connect.js", "connect.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/wol.js", "wol.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/ui.js", "ui.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/chart.umd.min.js", "chart.umd.min.js", "text/javascript; charset=utf-8");
        MapAsset(app, "/chartjs-LICENSE.md", "chartjs-LICENSE.md", "text/plain; charset=utf-8");
        MapAsset(app, "/chartjs-color-LICENSE.md", "chartjs-color-LICENSE.md", "text/plain; charset=utf-8");
        MapAsset(app, "/favicon.svg", "favicon.svg", "image/svg+xml");
    }

    public static async Task StreamAsync(HttpContext context, NodeStore store, UserStore users, IHostApplicationLifetime lifetime)
    {
        var subscription = store.Subscribe();
        if (subscription is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.RetryAfter = "3";
            return;
        }

        using var lifetimeToken = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, lifetime.ApplicationStopping);
        var stopping = lifetimeToken.Token;
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-cache, no-transform";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        try
        {
            var snapshot = JsonSerializer.Serialize(subscription.Snapshot, HubJson.Context.DashboardSnapshot);
            await WriteAsync(response, $"retry: 3000\nevent: snapshot\ndata: {snapshot}\n\n", stopping);
            await foreach (var update in subscription.Events.Reader.ReadAllAsync(stopping))
            {
                // The sign-in was checked when the stream was opened, which can be days ago. The heartbeat makes sure that this runs every
                // ten seconds. The browser then connects again and is refused.
                if (users.RequireViewerLogin && !users.IsCurrent(context.User))
                    return;
                if (update == DashboardEvent.Heartbeat)
                {
                    await WriteAsync(response, ": heartbeat\n\n", stopping);
                    continue;
                }

                var data = update switch
                {
                    { Name: "roster" } => "{}",
                    { Alerts: { } alerts } => JsonSerializer.Serialize(alerts, HubJson.Context.AlertState),
                    { Alert: { } alert } => JsonSerializer.Serialize(alert, HubJson.Context.AlertTransition),
                    { Point: { } point } => JsonSerializer.Serialize(new DashboardSample(update.Node!, point),
                        HubJson.Context.DashboardSample),
                    _ => JsonSerializer.Serialize(new DashboardStatus(update.Node!), HubJson.Context.DashboardStatus)
                };
                await WriteAsync(response, $"event: {update.Name}\ndata: {data}\n\n", stopping);
            }
        }
        catch (OperationCanceledException)
        {
            if (!stopping.IsCancellationRequested)
                context.Abort();
        }
        catch (IOException)
        {
            context.Abort();
        }
        finally
        {
            store.Unsubscribe(subscription);
        }
    }

    private static void MapAsset(WebApplication app, string route, string name, string contentType)
    {
        app.MapGet(route, IResult (HttpResponse response) =>
        {
            var stream = typeof(Dashboard).Assembly.GetManifestResourceStream($"ServerPulse.Web.{name}");
            if (stream is null)
                return Results.NotFound();

            response.Headers.CacheControl = "no-cache";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'self'";
            return Results.Stream(stream, contentType);
        });
    }

    private static async Task WriteAsync(HttpResponse response, string message, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await response.WriteAsync(message, timeout.Token);
        await response.Body.FlushAsync(timeout.Token);
    }
}

internal sealed record NodeStatus(string Hostname, string NodeRole, string Status, DateTimeOffset? LastSeenUtc, MetricSample? Latest,
    string? DisplayName = null, string? FullName = null, string? Group = null, int? SortOrder = null, DashboardThresholds? AlertLevels = null, bool CanWake = false);
internal sealed record DashboardSnapshot(NodeStatus[] Nodes, Dictionary<string, ChartPoint[]> History,
    DateTimeOffset ServerTimeUtc, ActiveAlert[] ActiveAlerts, DashboardThresholds Thresholds, AlertState? Alerts = null);
internal sealed record DashboardThresholds(double CpuPercent, double MemoryPercent, double DrivePercent,
    double CpuTemperature, double GpuTemperature, double HddTemperature, double SsdTemperature)
{
    public static DashboardThresholds From(AlertOptions options) => new(options.Cpu.RaisePercent, options.Memory.RaisePercent,
        options.Drive.RaisePercent, options.CpuTemperature.RaiseCelsius, options.GpuTemperature.RaiseCelsius,
        options.HddTemperature.RaiseCelsius, options.SsdTemperature.RaiseCelsius);
}
internal sealed record DashboardSample(NodeStatus Node, ChartPoint Point);
internal sealed record DashboardStatus(NodeStatus Node);
internal sealed record DashboardSubscription(DashboardSnapshot Snapshot, Channel<DashboardEvent> Events);

internal sealed record DashboardEvent(string Name, NodeStatus? Node = null, ChartPoint? Point = null, AlertTransition? Alert = null,
    AlertState? Alerts = null)
{
    public static DashboardEvent Heartbeat { get; } = new("heartbeat");
}

internal sealed record ChartPoint(DateTimeOffset ReceivedAtUtc, double? CpuUsagePercent, double? MemoryUsedPercent,
    ChartDisk[]? Disks, NetworkMetrics[]? Network, ChartGpu[]? Gpus = null, ChartTemperature[]? Temperatures = null, ChartPower? Power = null)
{
    public static ChartPoint From(MetricSample sample, DateTimeOffset receivedAt) => new(receivedAt,
        sample.Cpu.UsagePercent, sample.Memory.UsedPercent,
        sample.Disks?.Select(disk => new ChartDisk(disk.Drive, disk.ReadMbPerSecond, disk.WriteMbPerSecond)).ToArray(),
        sample.Network,
        sample.Gpus?.Select(gpu => new ChartGpu(gpu.Id, gpu.Name, gpu.UsagePercent,
            gpu.MemoryUsedGb is { } used && gpu.MemoryTotalGb is > 0 and var total ? Math.Min(100, used / total * 100) : null)).ToArray(),
        ReadTemperatures(sample) is { Length: > 0 } temperatures ? temperatures : null, ChartPower.From(sample));

    /// <summary>Every temperature in a sample, keyed the same way as the history database ("temp:" + Id).</summary>
    public static ChartTemperature[] ReadTemperatures(MetricSample sample)
    {
        List<ChartTemperature> result = [];
        foreach (var zone in sample.Thermal?.Zones ?? [])
            if (zone.TemperatureCelsius is { } celsius)
                result.Add(new ChartTemperature($"zone:{zone.Name}", zone.Name, "Thermal zone", celsius));
        foreach (var sensor in sample.System?.Sensors ?? [])
            result.Add(new ChartTemperature($"hw:{sensor.Id}", sensor.Name, sensor.Kind, sensor.Celsius));
        foreach (var gpu in sample.Gpus ?? [])
            if (gpu.TemperatureCelsius is { } celsius)
                result.Add(new ChartTemperature($"gpu:{gpu.Id}", gpu.Name, "GPU", celsius));
        foreach (var disk in sample.PhysicalDisks ?? [])
            if (disk.TemperatureCelsius is { } celsius)
                result.Add(new ChartTemperature($"disk:{disk.Id}", disk.Name, disk.MediaType ?? "Drive", celsius));
        return [.. result];
    }
}

internal sealed record ChartTemperature(string Id, string Name, string Kind, double Celsius);

internal sealed record ChartGpu(string Id, string Name, double? UsagePercent, double? MemoryUsedPercent);

internal sealed record ChartDisk(string Drive, double? ReadMbPerSecond, double? WriteMbPerSecond);

internal sealed record AgentCheck(string Hostname, string? FullName = null, bool AllowPending = false);

internal static class HubJson
{
    public static HubJsonContext Context { get; } = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new UtcDateTimeOffsetConverter() }
    });
}

[JsonSerializable(typeof(NodeStatus[]))]
[JsonSerializable(typeof(DashboardSnapshot))]
[JsonSerializable(typeof(DashboardSample))]
[JsonSerializable(typeof(DashboardStatus))]
[JsonSerializable(typeof(AlertTransition))]
[JsonSerializable(typeof(HourlyPeaksResponse))]
[JsonSerializable(typeof(HourlyCheckpoint))]
[JsonSerializable(typeof(RoleHistoryResponse))]
[JsonSerializable(typeof(AgentCheck))]
[JsonSerializable(typeof(HistoryResponse))]
[JsonSerializable(typeof(MachinesFile))]
[JsonSerializable(typeof(UsersFile))]
[JsonSerializable(typeof(AuthState))]
[JsonSerializable(typeof(SetupRequest))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(NewUserRequest))]
[JsonSerializable(typeof(PasswordRequest))]
[JsonSerializable(typeof(ViewModeRequest))]
[JsonSerializable(typeof(ApproveRequest))]
[JsonSerializable(typeof(RenameRequest))]
[JsonSerializable(typeof(ReorderRequest))]
[JsonSerializable(typeof(UpdateInfo))]
[JsonSerializable(typeof(VersionInfo))]
[JsonSerializable(typeof(PingFile))]
[JsonSerializable(typeof(HubUpdateState))]
[JsonSerializable(typeof(PingState[]))]
[JsonSerializable(typeof(PingRequest))]
[JsonSerializable(typeof(PingTarget))]
[JsonSerializable(typeof(ConnectFile))]
[JsonSerializable(typeof(ConnectState[]))]
[JsonSerializable(typeof(ConnectTarget))]
[JsonSerializable(typeof(WolFile))]
[JsonSerializable(typeof(WolState[]))]
[JsonSerializable(typeof(WolDevice))]
[JsonSerializable(typeof(WolDeviceRequest))]
[JsonSerializable(typeof(MachineWolRequest))]
[JsonSerializable(typeof(AgentUpdateOffer))]
[JsonSerializable(typeof(AgentUpdateProblem))]
[JsonSerializable(typeof(AlertThresholds))]
[JsonSerializable(typeof(ManageState))]
[JsonSerializable(typeof(AlertState))]
[JsonSerializable(typeof(MuteRequest))]
[JsonSerializable(typeof(PauseRequest))]
[JsonSerializable(typeof(AlertEntryRequest))]
[JsonSerializable(typeof(AlertHistoryPage))]
[JsonSerializable(typeof(PowerFile))]
[JsonSerializable(typeof(PowerReport))]
[JsonSerializable(typeof(PowerSettingsRequest))]
[JsonSerializable(typeof(InstallCodeReply))]
[JsonSerializable(typeof(AgentSetupReply))]
[JsonSerializable(typeof(ErrorMessage))]
internal sealed partial class HubJsonContext : JsonSerializerContext;
