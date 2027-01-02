using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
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

var roster = ComputerNames.ToDictionary(builder.Configuration.GetSection("Hub:Nodes").GetChildren(),
    node => node.Value ?? node.Key, "Hub:Nodes");
var nodeKeys = ComputerNames.ToDictionary<string?>(builder.Configuration.GetSection("Hub:NodeKeys").GetChildren(),
    node => node.Value, "Hub:NodeKeys");
var apiKeys = ApiKeys.Create(builder.Configuration["Hub:ApiKey"], nodeKeys, roster.Keys);

var dataPath = Path.GetFullPath(builder.Configuration["Hub:DataPath"] is { Length: > 0 } configuredData ? configuredData : "data",
    AppContext.BaseDirectory);
if (args is ["reset-admin"])
{
    var removed = UserStore.ResetAdmins(Path.Combine(dataPath, "users.json"));
    Console.WriteLine(removed == 0 ? "There was no administrator account to remove."
        : $"Removed {removed} administrator account(s). Restart the ServerPulse.Hub service, then open the Hub page and create a new one with the setup code in {Path.Combine(dataPath, "setup-code.txt")}.");
    return 0;
}

var userStore = new UserStore(Path.Combine(dataPath, "users.json"));
var machineRegistry = new MachineRegistry(Path.Combine(dataPath, "machines.json"), roster, TimeProvider.System);
roster = machineRegistry.Machines.ToDictionary(machine => machine.Name, machine => machine.Role, StringComparer.OrdinalIgnoreCase);
var alertThresholds = machineRegistry.Machines.Where(machine => machine.Alerts is not null).ToDictionary(machine => machine.Name, machine => machine.Alerts, StringComparer.OrdinalIgnoreCase);
var displayNames = machineRegistry.Machines.ToDictionary(machine => machine.Name, machine => machine.DisplayName, StringComparer.OrdinalIgnoreCase);
builder.Services.AddSingleton(userStore);
builder.Services.AddSingleton(machineRegistry);
builder.Services.AddSingleton<SetupCode>();
builder.Services.AddSingleton<CurrentInstallCode>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "serverpulse.session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    };
    options.Events.OnValidatePrincipal = async context =>
    {
        if (!context.HttpContext.RequestServices.GetRequiredService<UserStore>().IsCurrent(context.Principal))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }
    };
});
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("Admin", policy => policy.RequireAuthenticatedUser().RequireRole(UserStore.Admin))
    .AddPolicy("Viewer", policy => policy.RequireAssertion(context =>
        !userStore.RequireViewerLogin || context.User.Identity?.IsAuthenticated == true));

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
var pingOptions = builder.Configuration.GetSection("Hub:Ping").Get<PingOptions>() ?? new PingOptions();
pingOptions.Validate();
var wolOptions = builder.Configuration.GetSection("Hub:Wol").Get<WolOptions>() ?? new WolOptions();
wolOptions.Validate();
var connectOptions = builder.Configuration.GetSection("Hub:Connect").Get<ConnectOptions>() ?? new ConnectOptions();
connectOptions.Validate();
var historyOptions = builder.Configuration.GetSection("Hub:History").Get<HistoryOptions>() ?? new HistoryOptions();
historyOptions.Validate();
if (historyOptions.Enabled)
{
    builder.Services.AddSingleton(provider => new HistoryStore(Path.Combine(dataPath, "serverpulse.db"), historyOptions,
        provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<HistoryStore>>()));
    builder.Services.AddSingleton(provider => new PowerSettings(Path.Combine(dataPath, "power.json"), provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<PowerSettings>>()));
    builder.Services.AddSingleton(provider => new PowerHistory(Path.Combine(dataPath, "serverpulse.db"), historyOptions.PowerDays, provider.GetRequiredService<PowerSettings>(),
        provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<PowerHistory>>()));
    builder.Services.AddSingleton<IMetricHistory>(provider => new CombinedHistory(provider.GetRequiredService<HistoryStore>(), provider.GetRequiredService<PowerHistory>()));
    builder.Services.AddHostedService<HistoryDatabaseWorker>();
}
builder.Services.AddSingleton(provider => new AlertCenter(Path.Combine(dataPath, "alerts.json"), provider.GetRequiredService<ILogger<AlertCenter>>(),
    new AlertLog(Path.Combine(dataPath, "serverpulse.db"), historyOptions.AlertDays, provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<AlertLog>>())));
builder.Services.AddSingleton(provider =>
{
    var store = new NodeStore(roster, provider.GetRequiredService<TimeProvider>(),
        provider.GetRequiredService<ILogger<NodeStore>>(), alertOptions, provider.GetRequiredService<IAlertNotifier>(), displayNames, provider.GetService<IMetricHistory>(),
        provider.GetRequiredService<AlertCenter>());
    foreach (var (name, thresholds) in alertThresholds)
        store.SetAlertThresholds(name, thresholds);
    var savedMachines = provider.GetRequiredService<MachineRegistry>().Machines;
    var savedOrders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    foreach (var machine in savedMachines)
    {
        if (machine.Group is not null)
            store.UpdateMetadata(machine.Name, machine.DisplayName, machine.Group);
        if (machine.Wol is not null)
            store.SetCanWake(machine.Name, true);
        if (machine.SortOrder is { } order)
            savedOrders[machine.Name] = order;
    }
    if (savedOrders.Count > 0)
        store.SetSortOrders(savedOrders);
    store.DropUnwatchedAlerts(AdminApi.CheckAlertIds(pingOptions.Enabled ? provider.GetRequiredService<PingTargets>() : null,
        connectOptions.Enabled ? provider.GetRequiredService<ConnectTargets>() : null));
    return store;
});
var historyPath = builder.Configuration["Hub:HistoryPath"];
builder.Services.AddSingleton(new HistoryLocation(string.IsNullOrWhiteSpace(historyPath)
    ? "data/hourly-peaks.json" : historyPath));
builder.Services.AddHostedService<HistoryPersistence>();
builder.Services.AddHostedService<HistoryMaintenance>();
var updateOptions = builder.Configuration.GetSection("Hub:Updates").Get<UpdateOptions>() ?? new UpdateOptions();
updateOptions.Validate();
builder.Services.AddSingleton(updateOptions);
builder.Services.AddSingleton(provider =>
{
    var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
    client.DefaultRequestHeaders.UserAgent.ParseAdd("ServerPulse-Hub");
    var version = typeof(UpdateService).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}" : "0.0.0";
    return new UpdateService(client, updateOptions, dataPath, provider.GetRequiredService<TimeProvider>(), version);
});
builder.Services.AddHostedService<UpdateCheckWorker>();
builder.Services.AddSingleton(pingOptions);
builder.Services.AddSingleton(new PingTargets(Path.Combine(dataPath, "ping-targets.json")));
builder.Services.AddSingleton<PingWorker>(provider => new PingWorker(provider.GetRequiredService<PingTargets>(), pingOptions,
    provider.GetRequiredService<TimeProvider>(), new StoreAlertNotifier(provider.GetRequiredService<NodeStore>()), provider.GetRequiredService<ILogger<PingWorker>>(),
    provider.GetService<HistoryStore>(), provider.GetRequiredService<AlertCenter>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<PingWorker>());
builder.Services.AddSingleton(new ConnectTargets(Path.Combine(dataPath, "connect-targets.json"), pingOptions.AllowAnyAddress));
builder.Services.AddSingleton<IConnector, TcpConnector>();
builder.Services.AddSingleton(provider => new ConnectWorker(provider.GetRequiredService<ConnectTargets>(), connectOptions, provider.GetRequiredService<IConnector>(),
    provider.GetRequiredService<TimeProvider>(), new StoreAlertNotifier(provider.GetRequiredService<NodeStore>()), provider.GetRequiredService<ILogger<ConnectWorker>>(),
    provider.GetRequiredService<PingWorker>().States, provider.GetService<HistoryStore>(), provider.GetRequiredService<AlertCenter>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<ConnectWorker>());
builder.Services.AddSingleton(wolOptions);
builder.Services.AddSingleton(new WolDevices(Path.Combine(dataPath, "wol.json")));
builder.Services.AddSingleton<IWolSender, UdpWolSender>();
builder.Services.AddSingleton(provider => new WolWorker(provider.GetRequiredService<WolDevices>(), wolOptions, pingOptions,
    provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<ILogger<WolWorker>>()));
builder.Services.AddHostedService(provider => provider.GetRequiredService<WolWorker>());

var app = builder.Build();
if (!userStore.HasAdmin)
{
    try
    {
        app.Services.GetRequiredService<SetupCode>().Issue(Path.Combine(dataPath, "setup-code.txt"));
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogWarning(exception, "Could not write the dashboard setup code to {Path}.", Path.Combine(dataPath, "setup-code.txt"));
    }
}
app.UseAuthentication();
app.UseAuthorization();
AdminApi.Map(app, dataPath);
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (certificateFingerprint is null)
        return;
    app.Logger.LogInformation("Hub HTTPS certificate SHA-256 fingerprint (set as Agent:HubCertificateSha256): {Fingerprint}", certificateFingerprint);
    var host = builder.Configuration["Hub:Tls:Host"] is { Length: > 0 } configuredHost ? configuredHost : Environment.MachineName;
    var code = InstallCode.Create($"https://{host}:{tlsPort}", builder.Configuration["Hub:ApiKey"]!, certificateFingerprint);
    app.Services.GetRequiredService<CurrentInstallCode>().Value = code;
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
app.MapGet("/api/agent/update", async (string? hostname, HttpRequest request, UpdateService updates, NodeStore store, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(hostname) || hostname.Length > 255 || !apiKeys.Authorizes(hostname, SuppliedKey(request)))
        return Results.Unauthorized();
    hostname = ComputerNames.Normalize(hostname);
    // An Agent that already runs the newest release has nothing to fetch: drop it from the queue.
    if (updates.LatestVersion is { } latest && store.AgentVersion(hostname) is { } running && !UpdateService.IsNewer(latest, running))
    {
        updates.Unqueue(hostname);
        return Results.NoContent();
    }
    return await updates.GetOfferAsync(hostname, cancellationToken) is { } offer
        ? Results.Json(offer.Offer, HubJson.Context.AgentUpdateOffer)
        : Results.NoContent();
});
app.MapGet("/api/agent/update/package", async (string? hostname, HttpRequest request, UpdateService updates, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(hostname) || hostname.Length > 255 || !apiKeys.Authorizes(hostname, SuppliedKey(request)))
        return Results.Unauthorized();
    hostname = ComputerNames.Normalize(hostname);
    if (await updates.GetOfferAsync(hostname, cancellationToken) is not { } offer)
        return Results.NotFound();
    updates.Unqueue(hostname);
    updates.MarkDelivered(hostname);
    return Results.File(offer.Path, "application/zip");
});
// An Agent checks the signature itself; when it refuses an update, the administrator should see that and why.
app.MapPost("/api/agent/update/problem", async (string? hostname, HttpRequest request, UpdateService updates) =>
{
    if (string.IsNullOrWhiteSpace(hostname) || hostname.Length > 255 || !apiKeys.Authorizes(hostname, SuppliedKey(request)))
        return Results.Unauthorized();
    hostname = ComputerNames.Normalize(hostname);
    AgentUpdateProblem? problem;
    try { problem = await request.ReadFromJsonAsync(HubJson.Context.AgentUpdateProblem, request.HttpContext.RequestAborted); }
    catch (Exception exception) when (exception is System.Text.Json.JsonException or InvalidOperationException or BadHttpRequestException) { problem = null; }
    if (!updates.MarkRefused(hostname, problem?.Reason))
        return Results.BadRequest();
    app.Logger.LogWarning("{Computer} refused the update from this Hub ({Reason}).", hostname, problem!.Reason);
    return Results.NoContent();
});
// Lets the dashboard tell which Agents are older than this Hub or than the newest published release.
app.MapGet("/api/version", (UpdateService updates, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(new VersionInfo(updates.CurrentVersion, updates.Info.LatestVersion), HubJson.Context.VersionInfo);
}).RequireAuthorization("Viewer");
app.MapGet("/api/ping", (PingWorker ping, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(ping.States().ToArray(), HubJson.Context.PingStateArray);
}).RequireAuthorization("Viewer");
app.MapGet("/api/wol", (WolWorker wol, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(wol.States().ToArray(), HubJson.Context.WolStateArray);
}).RequireAuthorization("Viewer");
app.MapGet("/api/ping/{id}/history", (string id, string? range, PingTargets targets, IServiceProvider services, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    if (targets.All.All(target => target.Id != id))
        return Results.NotFound();
    if (services.GetService<HistoryStore>() is not { Available: true } store)
        return Results.Json(new ErrorMessage("History is not available on this Hub."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
    return store.Query("ping", range ?? "", [$"ping:{id}:ms", $"ping:{id}:loss"]) is { } result
        ? Results.Json(result, HubJson.Context.HistoryResponse)
        : Results.Json(new ErrorMessage("Use range 24h, 7d or 30d."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status400BadRequest);
}).RequireAuthorization("Viewer");
app.MapGet("/api/connect", (ConnectWorker connect, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(connect.States().ToArray(), HubJson.Context.ConnectStateArray);
}).RequireAuthorization("Viewer");
app.MapGet("/api/connect/{id}/history", (string id, string? range, ConnectTargets targets, IServiceProvider services, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    if (targets.All.All(target => target.Id != id))
        return Results.NotFound();
    if (services.GetService<HistoryStore>() is not { Available: true } store)
        return Results.Json(new ErrorMessage("History is not available on this Hub."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
    return store.Query(ConnectWorker.HistoryHost, range ?? "", ConnectWorker.HistoryKeys(id)) is { } result
        ? Results.Json(result, HubJson.Context.HistoryResponse)
        : Results.Json(new ErrorMessage("Use range 24h, 7d or 30d."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status400BadRequest);
}).RequireAuthorization("Viewer");
app.MapGet("/api/alerts/history", (int? days, string? source, string? type, bool? expected, int? limit, NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    if (days is < 1 or > 3650)
        return Results.Json(new ErrorMessage("Use a period between 1 and 3650 days."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status400BadRequest);
    return store.AlertHistory(new AlertHistoryFilter(days ?? 30, source, type, expected ?? true, limit ?? 100)) is { } page
        ? Results.Json(page, HubJson.Context.AlertHistoryPage)
        : Results.Json(new ErrorMessage("The alert history could not be read. Try again."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
}).RequireAuthorization("Viewer");
app.MapGet("/api/power", (string? period, string? hostname, NodeStore store, IServiceProvider services, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    if (period is not ("7d" or "30d" or "12m"))
        return Results.Json(new ErrorMessage("Use period 7d, 30d or 12m."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status400BadRequest);
    return services.GetService<PowerHistory>()?.Report(period, hostname, store.GetNodes()) is { } report
        ? Results.Json(report, HubJson.Context.PowerReport)
        : Results.Json(new ErrorMessage("History is not available on this Hub."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
}).RequireAuthorization("Viewer");
app.MapGet("/api/nodes", (NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return Results.Json(store.GetNodes(), HubJson.Context.NodeStatusArray);
}).RequireAuthorization("Viewer");
app.MapGet("/api/nodes/{hostname}/hourly-peaks", (string hostname, NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return store.GetHourlyPeaks(hostname) is { } peaks
        ? Results.Json(peaks, HubJson.Context.HourlyPeaksResponse)
        : Results.NotFound();
}).RequireAuthorization("Viewer");
app.MapGet("/api/nodes/{hostname}/history", (string hostname, string? range, string? keys, NodeStore store, HttpResponse response,
    IServiceProvider services) =>
{
    response.Headers.CacheControl = "no-store";
    if (!store.IsKnownNode(hostname))
        return Results.NotFound();
    if (services.GetService<HistoryStore>() is not { Available: true } history)
        return Results.Json(new ErrorMessage("History is not available on this Hub."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status503ServiceUnavailable);
    var list = (keys ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return history.Query(store.CanonicalName(hostname), range ?? "", list) is { } result
        ? Results.Json(result, HubJson.Context.HistoryResponse)
        : Results.Json(new ErrorMessage("Use range 24h, 7d or 30d and one to 16 keys."), HubJson.Context.ErrorMessage, statusCode: StatusCodes.Status400BadRequest);
}).RequireAuthorization("Viewer");
app.MapGet("/api/nodes/{hostname}/role-history", (string hostname, NodeStore store, HttpResponse response) =>
{
    response.Headers.CacheControl = "no-store";
    return store.GetRoleHistory(hostname) is { } history
        ? Results.Json(history, HubJson.Context.RoleHistoryResponse)
        : Results.NotFound();
}).RequireAuthorization("Viewer");
app.MapGet("/api/stream", Dashboard.StreamAsync).RequireAuthorization("Viewer");
Dashboard.MapAssets(app);
app.Run();
return 0;

async Task<IResult> IngestAsync(HttpRequest request, NodeStore store, MachineRegistry machines, CancellationToken cancellationToken)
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

    if (store.Ingest(sample))
    {
        if (sample.System?.MacAddresses is [{ } firstMac, ..] && machines.LearnMac(sample.Hostname, firstMac))
            store.SetCanWake(ComputerNames.Normalize(sample.Hostname), true);
        return Results.NoContent();
    }
    // An unknown computer with a valid key waits for an administrator. Agents see the same 403 as before.
    machines.RecordPending(sample.Hostname, sample.FullName);
    return Results.StatusCode(StatusCodes.Status403Forbidden);
}

async Task<IResult> CheckAgentAsync(HttpRequest request, NodeStore store, MachineRegistry machines, CancellationToken cancellationToken)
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

    if (store.IsKnownNode(hostname))
        return Results.NoContent();
    var recorded = machines.RecordPending(hostname, check.FullName);
    return recorded && check.AllowPending ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.StatusCode(StatusCodes.Status403Forbidden);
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
