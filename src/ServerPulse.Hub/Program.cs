using System.Text.Json;
using Microsoft.Extensions.Logging.EventLog;
using ServerPulse.Contracts;
using ServerPulse.Hub;

const int maxSampleBytes = 64 * 1024;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});

builder.Services.AddWindowsService(options => options.ServiceName = "ServerPulse.Hub");
if (OperatingSystem.IsWindows())
    ConfigureAlertEventLog(builder.Logging);
var hasExplicitEndpoints = !string.IsNullOrWhiteSpace(builder.Configuration["urls"])
    || builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();
var useSelfSigned = !hasExplicitEndpoints && builder.Configuration.GetValue("Hub:Tls:SelfSigned", false);
var tlsPort = builder.Configuration.GetValue("Hub:Tls:Port", 7043);
if (tlsPort is < 1 or > 65535)
    throw new InvalidOperationException("Hub:Tls:Port must be 1-65535.");
string? certificateFingerprint = null;
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxSampleBytes;
    if (!useSelfSigned)
        return;
    var certificatePath = Path.GetFullPath(builder.Configuration["Hub:Tls:CertificatePath"] is { Length: > 0 } configured
        ? configured : "data/hub-certificate.pfx", AppContext.BaseDirectory);
    var certificate = HubCertificate.LoadOrCreate(certificatePath, Environment.MachineName, TimeProvider.System);
    certificateFingerprint = HubCertificate.Fingerprint(certificate);
    File.WriteAllText(Path.ChangeExtension(certificatePath, ".sha256"), certificateFingerprint + "\n");
    options.ListenAnyIP(tlsPort, listen => listen.UseHttps(certificate));
});
if (!hasExplicitEndpoints && !useSelfSigned)
{
    builder.WebHost.UseUrls("http://127.0.0.1:5080");
}

var roster = builder.Configuration.GetSection("Hub:Nodes").GetChildren()
    .ToDictionary(node => node.Key, node => node.Value ?? node.Key, StringComparer.OrdinalIgnoreCase);
if (roster.Count == 0)
    throw new InvalidOperationException("Configure at least one node under Hub:Nodes.");

var nodeKeys = builder.Configuration.GetSection("Hub:NodeKeys").GetChildren()
    .ToDictionary(node => node.Key, node => node.Value, StringComparer.OrdinalIgnoreCase);
var apiKeys = ApiKeys.Create(builder.Configuration["Hub:ApiKey"], nodeKeys, roster.Keys);

var alertOptions = builder.Configuration.GetSection("Hub:Alerts").Get<AlertOptions>() ?? new AlertOptions();
alertOptions.Validate();

var discordWebhook = DiscordNotifier.ParseWebhookUrl(builder.Configuration["Hub:Notifications:DiscordWebhookUrl"]);

builder.Services.AddSingleton(TimeProvider.System);
if (discordWebhook is null)
{
    builder.Services.AddSingleton<IAlertNotifier>(NoAlertNotifier.Instance);
}
else
{
    builder.Services.AddSingleton(provider => new DiscordNotifier(discordWebhook,
        new SocketsHttpHandler { AllowAutoRedirect = false }, provider.GetRequiredService<TimeProvider>(),
        provider.GetRequiredService<ILogger<DiscordNotifier>>()));
    builder.Services.AddSingleton<IAlertNotifier>(provider => provider.GetRequiredService<DiscordNotifier>());
    builder.Services.AddHostedService(provider => provider.GetRequiredService<DiscordNotifier>());
}
builder.Services.AddSingleton(provider => new NodeStore(roster, provider.GetRequiredService<TimeProvider>(),
    provider.GetRequiredService<ILogger<NodeStore>>(), alertOptions, provider.GetRequiredService<IAlertNotifier>()));
var historyPath = builder.Configuration["Hub:HistoryPath"];
builder.Services.AddSingleton(new HistoryLocation(string.IsNullOrWhiteSpace(historyPath)
    ? "data/hourly-peaks.json" : historyPath));
builder.Services.AddHostedService<HistoryPersistence>();
builder.Services.AddHostedService<HistoryMaintenance>();

var app = builder.Build();
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (certificateFingerprint is null)
        return;
    app.Logger.LogInformation("Hub HTTPS certificate SHA-256 fingerprint (set as Agent:HubCertificateSha256): {Fingerprint}", certificateFingerprint);
    var host = builder.Configuration["Hub:Tls:Host"] is { Length: > 0 } configuredHost ? configuredHost : Environment.MachineName;
    var code = InstallCode.Create($"https://{host}:{tlsPort}", builder.Configuration["Hub:ApiKey"]!, certificateFingerprint);
    var codePath = Path.Combine(AppContext.BaseDirectory, "data", "install-code.txt");
    try
    {
        InstallCode.Write(codePath, code);
        app.Logger.LogInformation("Agent install code written to {Path}. It contains the API key; treat it as a secret.", codePath);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogWarning(exception, "Could not write the Agent install code to {Path}.", codePath);
    }
});
app.MapPost("/api/ingest", IngestAsync);
app.MapPost("/api/agent/check", CheckAgentAsync);
app.MapGet("/api/nodes", (NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(store.GetNodes(), HubJson.Context.NodeStatusArray);
});
app.MapGet("/api/nodes/{hostname}/hourly-peaks", (string hostname, NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return store.GetHourlyPeaks(hostname) is { } peaks
        ? Results.Json(peaks, HubJson.Context.HourlyPeaksResponse)
        : Results.NotFound();
});
app.MapGet("/api/nodes/{hostname}/role-history", (string hostname, NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return store.GetRoleHistory(hostname) is { } history
        ? Results.Json(history, HubJson.Context.RoleHistoryResponse)
        : Results.NotFound();
});
app.MapGet("/api/stream", Dashboard.StreamAsync);
Dashboard.MapAssets(app);
app.Run();

async Task<IResult> IngestAsync(HttpRequest request, NodeStore store, CancellationToken cancellationToken)
{
    if (RejectAgentRequest(request) is { } rejection)
        return rejection;

    MetricSample? sample;
    try
    {
        sample = await MetricJson.ReadIngestAsync(request.Body, cancellationToken);
    }
    catch (JsonException)
    {
        return Results.BadRequest("Expected a valid version 1 or version 2 metrics payload.");
    }
    catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    if (sample is null)
        return Results.BadRequest("A metrics payload is required.");
    if (MetricValidation.Validate(sample) is { } validationError)
        return Results.BadRequest(validationError);

    if (!apiKeys.Authorizes(sample.Hostname, SuppliedKey(request)))
        return Results.Unauthorized();

    return store.Ingest(sample) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status403Forbidden);
}

async Task<IResult> CheckAgentAsync(HttpRequest request, NodeStore store, CancellationToken cancellationToken)
{
    if (RejectAgentRequest(request) is { } rejection)
        return rejection;

    AgentCheck? check;
    try
    {
        check = await JsonSerializer.DeserializeAsync(request.Body, HubJson.Context.AgentCheck, cancellationToken);
    }
    catch (JsonException)
    {
        return Results.BadRequest("Expected a JSON object containing the Windows hostname.");
    }
    catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    if (check?.Hostname is not { Length: <= 255 } hostname || string.IsNullOrWhiteSpace(hostname))
        return Results.BadRequest("A valid Windows hostname is required.");

    if (!apiKeys.Authorizes(hostname, SuppliedKey(request)))
        return Results.Unauthorized();

    return store.IsKnownNode(hostname) ? Results.NoContent() : Results.StatusCode(StatusCodes.Status403Forbidden);
}

// RejectAgentRequest has already proven the header holds exactly one known key.
static string SuppliedKey(HttpRequest request) => request.Headers["X-Api-Key"].ToString();

IResult? RejectAgentRequest(HttpRequest request)
{
    if (!request.Headers.TryGetValue("X-Api-Key", out var suppliedKey) || suppliedKey.Count != 1
        || suppliedKey[0] is not { } candidate || !apiKeys.IsKnown(candidate))
    {
        return Results.Unauthorized();
    }

    if (!request.HasJsonContentType())
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    if (request.ContentLength > maxSampleBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

    return null;
}

static void ConfigureAlertEventLog(ILoggingBuilder logging)
{
    logging.AddEventLog(options =>
    {
        if (!OperatingSystem.IsWindows())
            return;

        options.LogName = "Application";
        options.SourceName = "ServerPulse.Hub";
        options.Filter = (category, level) => level >= LogLevel.Warning ||
            (category == typeof(NodeStore).FullName && level >= LogLevel.Information);
    });
    logging.AddFilter<EventLogLoggerProvider>(typeof(NodeStore).FullName, LogLevel.Information);
}

public partial class Program;
