using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace ServerPulse.Hub;

internal sealed record AuthState(bool SetupRequired, bool SignedIn, string? User, string? Role, bool RequireViewerLogin);
internal sealed record SetupRequest(string? Code, string? Name, string? Password);
internal sealed record LoginRequest(string? Name, string? Password);
internal sealed record NewUserRequest(string? Name, string? Password, string? Role);
internal sealed record PasswordRequest(string? CurrentPassword, string? NewPassword);
internal sealed record ViewModeRequest(bool RequireViewerLogin);
internal sealed record ApproveRequest(string? DisplayName);
internal sealed record RenameRequest(string? DisplayName, string? Group = null);
internal sealed record ReorderRequest(string[]? Order);
internal sealed record ManageState(MachineEntry[] Machines, PendingEntry[] Pending, UserSummary[] Users, bool RequireViewerLogin,
    long HistoryBytes = 0, UpdateInfo? Update = null, DashboardThresholds? AlertDefaults = null, PingTarget[]? Ping = null,
    Dictionary<string, string>? AgentVersions = null, HubUpdateState? HubUpdate = null, ConnectTarget[]? Connect = null, PowerSettingsView? Power = null,
    WolDevice[]? Wol = null);
internal sealed record ErrorMessage(string Error,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Code = null);
/// <param name="Hours">24 or 168; without it the mute lasts until the alert clears.</param>
internal sealed record MuteRequest(string? Id, int? Hours = null);
/// <param name="Scope">See <see cref="AlertPause"/>.</param>
/// <param name="Minutes">30, 60 or 120; not used to end a pause.</param>
internal sealed record PauseRequest(string? Scope, string? Hostname = null, int? Minutes = null, string? Note = null);
/// <param name="Nearby">Also change the alerts that started around the same time.</param>
internal sealed record AlertEntryRequest(long Key, bool Nearby = false, string? Note = null, bool Expected = false);
internal sealed record PingRequest(string? Name, string? Address);
internal sealed record InstallCodeReply(string Code);
internal sealed record AgentSetupReply(string Version);
internal sealed record VersionInfo(string HubVersion, string? LatestVersion);

/// <summary>Sign-in, account and machine management endpoints. Everything that changes state needs the custom request header.</summary>
internal static class AdminApi
{
    public const string RequestHeader = "X-ServerPulse-Request";
    public const string StampClaim = "serverpulse.stamp";

    /// <summary>The alerts that belong to a network check still on one of the lists.</summary>
    public static IEnumerable<string> CheckAlertIds(PingTargets? pings, ConnectTargets? connections) =>
        [.. pings?.All.Select(target => PingWorker.AlertId(target.Id)) ?? [], .. connections?.All.Select(target => ConnectWorker.AlertId(target.Id)) ?? [],
            .. connections?.All.Any(ConnectWorker.IsInternet) == true ? [ConnectWorker.OccasionalId] : Array.Empty<string>()];

    public static void Map(WebApplication app, string dataPath)
    {
        var setupCodePath = Path.Combine(dataPath, "setup-code.txt");
        var auth = app.MapGroup("/api/auth").AddEndpointFilter(RequireRequestHeader);
        var admin = app.MapGroup("/api/admin").AddEndpointFilter(RequireRequestHeader).RequireAuthorization("Admin");

        auth.MapGet("/state", (HttpContext context, UserStore users, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Json(StateOf(context, users), HubJson.Context.AuthState);
        });

        auth.MapPost("/setup", async (HttpContext context, UserStore users, SetupCode setup, LoginThrottle throttle) =>
        {
            if (users.HasAdmin)
                return Error("An administrator already exists.", StatusCodes.Status409Conflict);
            var request = await ReadAsync(context.Request, HubJson.Context.SetupRequest);
            if (request is null)
                return Error("Send the setup code, a name and a password.");
            var address = AddressOf(context);
            if (!throttle.TryBegin(address))
                return TooManyAttempts(context);
            if (!setup.Matches(request.Code))
                return Error("That setup code is not right. It is in data\\setup-code.txt on the Hub computer.", StatusCodes.Status401Unauthorized);
            throttle.Succeed(address);
            if (users.Add(request.Name ?? "", request.Password ?? "", UserStore.Admin) is { } problem)
                return Error(problem);
            setup.Consume(setupCodePath);
            await SignInAsync(context, users, request.Name!, UserStore.Admin);
            return Results.Json(StateOf(context, users, request.Name, UserStore.Admin), HubJson.Context.AuthState);
        });

        auth.MapPost("/login", async (HttpContext context, UserStore users, LoginThrottle throttle) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.LoginRequest);
            // No account can have an invalid name, so all of those count as one.
            var name = request?.Name is { } given && UserStore.ValidateName(given) is null ? given : "";
            var keys = new[] { AddressOf(context), "user:" + name.ToLowerInvariant() };
            if (!throttle.TryBegin(keys))
                return TooManyAttempts(context);
            var user = request is null ? null : users.Verify(name, request.Password ?? "");
            if (user is null)
                return Error("Wrong name or password.", StatusCodes.Status401Unauthorized);
            throttle.Succeed(keys);
            await SignInAsync(context, users, user.Name, user.Role);
            return Results.Json(StateOf(context, users, user.Name, user.Role), HubJson.Context.AuthState);
        });

        auth.MapPost("/logout", async (HttpContext context, UserStore users) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Json(StateOf(context, users, signedOut: true), HubJson.Context.AuthState);
        });

        auth.MapPost("/password", async (HttpContext context, UserStore users, LoginThrottle throttle) =>
        {
            if (context.User.Identity?.Name is not { } name)
                return Error("Sign in first.", StatusCodes.Status401Unauthorized);
            var request = await ReadAsync(context.Request, HubJson.Context.PasswordRequest);
            if (request is null)
                return Error("Send the current and the new password.");
            // Before the current password is checked: that can renew an old hash, which would end this session if the change then failed.
            if (UserStore.ValidatePassword(request.NewPassword) is { } invalid)
                return Error(invalid);
            var key = "user:" + name.ToLowerInvariant();
            if (!throttle.TryBegin(key))
                return TooManyAttempts(context);
            if (users.Verify(name, request.CurrentPassword ?? "") is null)
                return Error("The current password is wrong.", StatusCodes.Status401Unauthorized);
            throttle.Succeed(key);
            if (users.ChangePassword(name, request.NewPassword ?? "") is { } problem)
                return Error(problem);
            // This session made the change, so it stays signed in; every other one does not.
            await SignInAsync(context, users, name, users.RoleOf(name)!);
            return Results.NoContent();
        });

        admin.MapGet("/manage", (UserStore users, MachineRegistry machines, NodeStore store, HttpResponse response, IServiceProvider services) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Json(new ManageState([.. machines.Machines], [.. machines.Pending], [.. users.List()], users.RequireViewerLogin,
                    services.GetService<HistoryStore>()?.SizeBytes ?? 0, services.GetService<UpdateService>()?.Info, store.DefaultThresholds, [.. services.GetRequiredService<PingTargets>().All],
                    store.GetNodes().Where(node => node.Latest?.System?.AgentVersion is not null)
                        .ToDictionary(node => node.Hostname, node => node.Latest!.System!.AgentVersion!, StringComparer.OrdinalIgnoreCase),
                    services.GetService<UpdateService>()?.HubUpdate, [.. services.GetRequiredService<ConnectTargets>().All], services.GetService<PowerSettings>()?.View(),
                    [.. services.GetRequiredService<WolDevices>().All]),
                HubJson.Context.ManageState);
        });

        admin.MapPost("/machines/{name}/approve", async (string name, HttpContext context, MachineRegistry machines, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.ApproveRequest) ?? new ApproveRequest(null);
            if (!MachineRegistry.IsValidDisplayName(request.DisplayName))
                return Error("Use a display name of up to 64 characters.");
            if (machines.Approve(name, request.DisplayName) is not { } machine)
                return Error("That computer is not waiting for approval.", StatusCodes.Status404NotFound);
            store.AddNode(machine.Name, machine.Role, machine.DisplayName);
            return Results.NoContent();
        });

        admin.MapPost("/machines/{name}/reject", (string name, MachineRegistry machines) =>
            machines.Reject(name) ? Results.NoContent() : Error("That computer is not waiting for approval.", StatusCodes.Status404NotFound));

        admin.MapPut("/machines/order", async (HttpContext context, MachineRegistry machines, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.ReorderRequest);
            if (request?.Order is null || request.Order.Length == 0)
                return Error("Provide the ordered list of computers.");
            var orders = machines.Reorder(request.Order);
            store.SetSortOrders(orders);
            return Results.NoContent();
        });

        admin.MapPut("/machines/{name}", async (string name, HttpContext context, MachineRegistry machines, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.RenameRequest);
            if (request is null || !MachineRegistry.IsValidDisplayName(request.DisplayName))
                return Error("Use a display name of up to 64 characters.");
            if (!MachineRegistry.IsValidGroup(request.Group))
                return Error("Use a group name of up to 40 characters.");
            if (!machines.Update(name, request.DisplayName, request.Group))
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            store.UpdateMetadata(ComputerNames.Normalize(name), MachineRegistry.Clean(request.DisplayName), MachineRegistry.Clean(request.Group));
            return Results.NoContent();
        });

        admin.MapPost("/hub/update", async (UpdateService updates, CancellationToken cancellationToken) =>
            await updates.RequestHubUpdateAsync(cancellationToken) is { } problem
                ? Error(problem, StatusCodes.Status409Conflict)
                : Results.StatusCode(StatusCodes.Status202Accepted));

        admin.MapPost("/updates/check", async (UpdateService updates, CancellationToken cancellationToken) =>
        {
            await updates.CheckAsync(cancellationToken);
            return Results.Json(updates.Info, HubJson.Context.UpdateInfo);
        });

        // The code contains the API key, so it is only sent on request, never as part of the Manage state. POST: needs the request header.
        admin.MapPost("/install-code", (HttpContext context, CurrentInstallCode installCode, ILogger<CurrentInstallCode> logger) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (installCode.Value is not { } code)
                return Error("This Hub has no install code because it does not use its own certificate.", StatusCodes.Status404NotFound);
            logger.LogInformation("The Agent install code was given to administrator {User}.", context.User.Identity?.Name);
            return Results.Json(new InstallCodeReply(code), HubJson.Context.InstallCodeReply);
        });

        // Two steps, so a failed download is explained on the page: POST fetches and checks the wizard, GET sends it to the browser.
        admin.MapPost("/agent-setup", async (UpdateService updates, CancellationToken cancellationToken) =>
            await updates.GetAgentSetupAsync(cancellationToken) is { } setup
                ? Results.Json(new AgentSetupReply(setup.Version), HubJson.Context.AgentSetupReply)
                : Error("Could not get the Agent setup from GitHub. Check the Hub's internet connection and try again.", StatusCodes.Status502BadGateway));

        admin.MapGet("/agent-setup", async (HttpResponse response, UpdateService updates, CancellationToken cancellationToken) =>
        {
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            return await updates.GetAgentSetupAsync(cancellationToken) is { } setup
                ? Results.File(setup.Path, "application/octet-stream", Path.GetFileName(setup.Path))
                : Results.NotFound();
        });

        // Queues one computer, or every approved computer when name is "all". Agents fetch the package on their next poll.
        admin.MapPost("/machines/{name}/update", (string name, MachineRegistry machines, UpdateService updates, NodeStore store) =>
        {
            var targets = name.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? machines.Machines.Select(machine => machine.Name).ToArray()
                : machines.IsApproved(name) ? [ComputerNames.Normalize(name)] : [];
            if (targets.Length == 0)
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            // Computers that already run the newest release are left alone; one that has not reported a version is tried anyway.
            var needing = targets.Where(target => updates.LatestVersion is { } latest && (store.AgentVersion(target) is not { } running || UpdateService.IsNewer(latest, running))).ToArray();
            return needing.Count(updates.Queue) > 0 ? Results.NoContent() : Error("Every computer already runs the newest version, or no release has been found.", StatusCodes.Status409Conflict);
        });

        admin.MapPost("/ping", async (HttpContext context, PingTargets targets, PingOptions pingOptions) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PingRequest);
            if (request is null)
                return Error("Enter a name and an address.");
            var address = request.Address?.Trim();
            if (System.Net.IPAddress.TryParse(address, out var literal) && !PingPolicy.IsAllowed(literal, pingOptions.AllowAnyAddress))
                return Error(PingPolicy.NotAllowed);
            if (targets.Add(request.Name?.Trim(), address, out var created) is { } problem)
                return Error(problem);
            return Results.Json(created, HubJson.Context.PingTarget, statusCode: StatusCodes.Status201Created);
        });

        admin.MapDelete("/ping/{id}", (string id, PingTargets targets, ConnectTargets connections, NodeStore store) =>
        {
            if (!targets.Remove(id))
                return Error("That target is not on the list.", StatusCodes.Status404NotFound);
            store.DropUnwatchedAlerts(CheckAlertIds(targets, connections));
            return Results.NoContent();
        });

        admin.MapPost("/connect", async (HttpContext context, ConnectTargets targets) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PingRequest);
            if (request is null)
                return Error("Enter a name and an address.");
            if (targets.Add(request.Name?.Trim(), request.Address?.Trim(), out var created) is { } problem)
                return Error(problem);
            return Results.Json(created, HubJson.Context.ConnectTarget, statusCode: StatusCodes.Status201Created);
        });

        admin.MapDelete("/connect/{id}", (string id, ConnectTargets targets, PingTargets pings, NodeStore store) =>
        {
            if (!targets.Remove(id))
                return Error("That target is not on the list.", StatusCodes.Status404NotFound);
            store.DropUnwatchedAlerts(CheckAlertIds(pings, targets));
            return Results.NoContent();
        });

        // Alert ids contain slashes, so they travel in the body.
        admin.MapPost("/alerts/mute", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.MuteRequest);
            if (request is not { Id: { } id, Hours: null or 24 or 168 })
                return Error("Mute an alert for one day, seven days or until it clears.");
            return store.MuteAlert(id, request.Hours is { } hours ? TimeSpan.FromHours(hours) : null)
                ? Results.NoContent() : Error("That alert is no longer active.", StatusCodes.Status404NotFound);
        });

        admin.MapPost("/alerts/unmute", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.MuteRequest);
            return request?.Id is { } id && store.UnmuteAlert(id)
                ? Results.NoContent() : Error("That alert is not muted.", StatusCodes.Status404NotFound);
        });

        admin.MapPost("/alerts/pause", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PauseRequest);
            if (request is not { Scope: AlertPause.All or AlertPause.Checks or AlertPause.Node, Minutes: 30 or 60 or 120 })
                return Error("Pause alerts for 30 minutes, 1 hour or 2 hours.");
            var note = AlertLog.CleanNote(request.Note);
            if (note?.Length > AlertLog.MaxNoteLength)
                return Error("Use a note of up to 120 characters.");
            return store.PauseAlerts(request.Scope, request.Hostname, TimeSpan.FromMinutes(request.Minutes.Value), note)
                ? Results.NoContent() : Error("That computer is not on the list.", StatusCodes.Status404NotFound);
        });

        admin.MapPost("/alerts/resume", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PauseRequest);
            return request?.Scope is { } scope && store.ResumeAlerts(scope, request.Hostname)
                ? Results.NoContent() : Error("That pause is already over.", StatusCodes.Status404NotFound);
        });

        admin.MapPost("/alerts/history/edit", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.AlertEntryRequest);
            var note = AlertLog.CleanNote(request?.Note);
            if (note?.Length > AlertLog.MaxNoteLength)
                return Error("Use a note of up to 120 characters.");
            return ChangeHistory(store, log => request is not null && log.Edit(request.Key, request.Nearby, note, request.Expected));
        });

        admin.MapPost("/alerts/history/remove", async (HttpContext context, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.AlertEntryRequest);
            return ChangeHistory(store, log => request is not null && log.Remove(request.Key, request.Nearby));
        });

        admin.MapPut("/power", async (HttpContext context, NodeStore store, IServiceProvider services) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PowerSettingsRequest);
            if (services.GetService<PowerSettings>() is not { } power)
                return Error("History is not available on this Hub.", StatusCodes.Status503ServiceUnavailable);
            if (request?.Computers?.Any(computer => computer?.Name is not { } name || !store.IsKnownNode(name)) == true)
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            return request is not null && power.Change(request) ? Results.NoContent()
                : Error("Use a price from 0 to 1000000, a currency of up to 5 characters and 0 to 5000 watts.");
        });

        admin.MapPut("/machines/{name}/alerts", async (string name, HttpContext context, MachineRegistry machines, NodeStore store) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.AlertThresholds);
            if (!AlertThresholds.AreValidTemperatures(request))
                return Error("Use temperature limits between 30 and 120 degrees.");
            if (!AlertThresholds.IsValid(request))
                return Error("Use alert levels between 10 and 99 percent.");
            if (!machines.SetAlerts(name, request))
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            store.SetAlertThresholds(ComputerNames.Normalize(name), request);
            return Results.NoContent();
        });

        admin.MapPut("/machines/{name}/wol", async (string name, HttpContext context, MachineRegistry machines, NodeStore store, PingOptions pingOptions) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.MachineWolRequest);
            if (request is null)
                return Error("Enter a MAC address such as AA:BB:CC:DD:EE:FF.");
            WolConfig? config = null;
            if (!string.IsNullOrWhiteSpace(request.Mac))
            {
                var mac = WolPolicy.NormalizeMac(request.Mac);
                if (mac is null)
                    return Error("Enter a MAC address such as AA:BB:CC:DD:EE:FF.");
                var broadcast = string.IsNullOrWhiteSpace(request.Broadcast) ? null : request.Broadcast.Trim();
                if (!WolPolicy.IsValidBroadcast(broadcast, pingOptions.AllowAnyAddress))
                    return Error("Enter a valid LAN broadcast IPv4 address (for example 192.168.1.255) or leave it blank.");
                var port = request.Port ?? WolPolicy.DefaultPort;
                if (!WolPolicy.IsValidPort(port))
                    return Error("Use a port between 1 and 65535.");
                config = new WolConfig(mac, broadcast, port);
            }
            if (!machines.SetWol(name, config))
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            store.SetCanWake(ComputerNames.Normalize(name), config is not null);
            return Results.NoContent();
        });

        admin.MapPost("/machines/{name}/wake", async (string name, MachineRegistry machines, IWolSender sender, WolWorker wolWorker,
            CancellationToken cancellationToken) =>
        {
            if (machines.Find(name) is not { } machine)
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            if (machine.Wol is not { } wol)
                return Error("This computer has no MAC address saved yet.");
            if (!wolWorker.TryBeginWake($"node:{machine.Name}"))
                return Error("Wait a few seconds before sending another wake packet.", StatusCodes.Status429TooManyRequests);
            try
            {
                await sender.SendAsync(wol.Mac, wol.Broadcast, wol.Port, cancellationToken);
                return Results.NoContent();
            }
            catch (Exception exception) when (exception is System.Net.Sockets.SocketException or InvalidOperationException)
            {
                return Error("Could not send the wake packet.", StatusCodes.Status502BadGateway);
            }
        });

        admin.MapPost("/wol", async (HttpContext context, WolDevices devices, PingOptions pingOptions) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.WolDeviceRequest);
            if (request is null)
                return Error("Enter a name and a MAC address.");
            if (devices.Add(request.Name?.Trim(), request.Mac, request.Address, request.Broadcast,
                request.Port ?? WolPolicy.DefaultPort, pingOptions.AllowAnyAddress, out var created) is { } problem)
            {
                return Error(problem);
            }
            return Results.Json(created, HubJson.Context.WolDevice, statusCode: StatusCodes.Status201Created);
        });

        admin.MapDelete("/wol/{id}", (string id, WolDevices devices) =>
            devices.Remove(id) ? Results.NoContent() : Error("That Wake-on-LAN device is not on the list.", StatusCodes.Status404NotFound));

        admin.MapPost("/wol/{id}/wake", async (string id, WolDevices devices, IWolSender sender, WolWorker wolWorker,
            CancellationToken cancellationToken) =>
        {
            if (devices.Find(id) is not { } device)
                return Error("That Wake-on-LAN device is not on the list.", StatusCodes.Status404NotFound);
            if (!wolWorker.TryBeginWake($"wol:{device.Id}", device.Id))
                return Error("Wait a few seconds before sending another wake packet.", StatusCodes.Status429TooManyRequests);
            try
            {
                await sender.SendAsync(device.Mac, device.Broadcast, device.Port, cancellationToken);
                return Results.NoContent();
            }
            catch (Exception exception) when (exception is System.Net.Sockets.SocketException or InvalidOperationException)
            {
                return Error("Could not send the wake packet.", StatusCodes.Status502BadGateway);
            }
        });

        admin.MapDelete("/machines/{name}", (string name, MachineRegistry machines, NodeStore store) =>
        {
            if (!machines.Remove(name))
                return Error("That computer is not on the list.", StatusCodes.Status404NotFound);
            store.RemoveNode(ComputerNames.Normalize(name));
            return Results.NoContent();
        });

        admin.MapPost("/users", async (HttpContext context, UserStore users) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.NewUserRequest);
            if (request is null)
                return Error("Send a name, a password and a role.");
            return users.Add(request.Name ?? "", request.Password ?? "", request.Role ?? UserStore.Viewer) is { } problem
                ? Error(problem) : Results.NoContent();
        });

        admin.MapPut("/users/{name}/password", async (string name, HttpContext context, UserStore users) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.PasswordRequest);
            if (request is null)
                return Error("Send the new password.");
            if (users.ChangePassword(name, request.NewPassword ?? "") is { } problem)
                return Error(problem);
            if (name.Equals(context.User.Identity?.Name, StringComparison.OrdinalIgnoreCase))
                await SignInAsync(context, users, context.User.Identity!.Name!, UserStore.Admin);
            return Results.NoContent();
        });

        admin.MapDelete("/users/{name}", (string name, UserStore users) =>
            users.Remove(name) is { } problem ? Error(problem) : Results.NoContent());

        admin.MapPut("/settings/view-mode", async (HttpContext context, UserStore users) =>
        {
            var request = await ReadAsync(context.Request, HubJson.Context.ViewModeRequest);
            if (request is null)
                return Error("Send requireViewerLogin as true or false.");
            users.SetRequireViewerLogin(request.RequireViewerLogin);
            return Results.NoContent();
        });
    }

    private static async ValueTask<object?> RequireRequestHeader(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        // A page on another site cannot add a custom header without a CORS preflight, which the Hub never answers.
        if (!HttpMethods.IsGet(request.Method) && request.Headers[RequestHeader].ToString() != "1")
            return Error("Missing request header.", StatusCodes.Status400BadRequest);
        return await next(context);
    }

    private static IResult ChangeHistory(NodeStore store, Func<AlertLog, bool> change)
    {
        try
        {
            return store.ChangeAlertHistory(change) ? Results.NoContent() : Error("That entry is no longer in the history.", StatusCodes.Status404NotFound);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return Error("The alert history could not be changed. Try again.", StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<T?> ReadAsync<T>(HttpRequest request, JsonTypeInfo<T> typeInfo) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(request.Body, typeInfo, request.HttpContext.RequestAborted);
        }
        catch (Exception exception) when (exception is JsonException or BadHttpRequestException)
        {
            return null;
        }
    }

    private static AuthState StateOf(HttpContext context, UserStore users, string? name = null, string? role = null, bool signedOut = false)
    {
        if (!signedOut)
        {
            name ??= context.User.Identity?.IsAuthenticated == true ? context.User.Identity.Name : null;
            role ??= context.User.FindFirstValue(ClaimTypes.Role);
        }
        else
        {
            name = null;
            role = null;
        }
        return new AuthState(!users.HasAdmin, name is not null, name, role, users.RequireViewerLogin);
    }

    private static Task SignInAsync(HttpContext context, UserStore users, string name, string role)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, role), new Claim(StampClaim, users.StampOf(name)!)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    private static string AddressOf(HttpContext context) => "ip:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown");

    private static IResult Error(string message, int status = StatusCodes.Status400BadRequest, string? code = null) =>
        Results.Json(new ErrorMessage(message, code), HubJson.Context.ErrorMessage, statusCode: status);

    private static IResult TooManyAttempts(HttpContext context)
    {
        context.Response.Headers.RetryAfter = ((int)LoginThrottle.Window.TotalSeconds).ToString();
        return Error("Too many attempts. Wait a few minutes and try again.", StatusCodes.Status429TooManyRequests, "tooManyAttempts");
    }
}