using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class MachineTests : IDisposable
{
    private readonly HubFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    private async Task<HttpClient> AdminAsync()
    {
        var client = _factory.CookieClient();
        var code = File.ReadAllText(Path.Combine(_factory.DataDirectory, "setup-code.txt")).Trim();
        using var response = await client.SendJsonAsync(HttpMethod.Post, "/api/auth/setup", new { code, name = "boss", password = "correct horse battery" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private async Task<HttpStatusCode> PostAsync(string path, string body, string key = HubFactory.ApiKey)
    {
        using var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Api-Key", key);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task UnknownComputerWaitsForApprovalThenReports()
    {
        using var admin = await AdminAsync();
        var sample = TestData.Sample("NEW-PC") with { FullName = "NEW-PC-LONGER-NAME" };
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/ingest", TestData.Json(sample)));

        var manage = await admin.GetFromJsonAsync<JsonElement>("/api/admin/manage");
        var pending = manage.GetProperty("pending").EnumerateArray().Single();
        Assert.Equal("NEW-PC", pending.GetProperty("name").GetString());
        Assert.Equal("NEW-PC-LONGER-NAME", pending.GetProperty("fullName").GetString());

        using var approve = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/NEW-PC/approve", new { displayName = "Front desk" });
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("/api/ingest", TestData.Json(sample)));

        var nodes = await admin.GetFromJsonAsync<JsonElement>("/api/nodes");
        var node = nodes.EnumerateArray().Single(entry => entry.GetProperty("hostname").GetString() == "NEW-PC");
        Assert.Equal("Front desk", node.GetProperty("displayName").GetString());
        Assert.Equal("NEW-PC-LONGER-NAME", node.GetProperty("fullName").GetString());
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/admin/manage")).GetProperty("pending").EnumerateArray());
    }

    [Fact]
    public async Task AgentCheckReportsPendingOnlyWhenAsked()
    {
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/agent/check", """{"hostname":"CHECK-PC"}"""));
        Assert.Equal(HttpStatusCode.Accepted, await PostAsync("/api/agent/check", """{"hostname":"CHECK-PC","fullName":"CHECK-PC-FULL","allowPending":true}"""));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("/api/agent/check", """{"hostname":"NODE-A","allowPending":true}"""));
    }

    [Fact]
    public async Task AdministratorCanRenameRejectAndRemove()
    {
        using var admin = await AdminAsync();
        using var rename = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NODE-A", new { displayName = "Primary" });
        Assert.Equal(HttpStatusCode.NoContent, rename.StatusCode);
        var nodes = await admin.GetFromJsonAsync<JsonElement>("/api/nodes");
        Assert.Equal("Primary", nodes.EnumerateArray().Single(entry => entry.GetProperty("hostname").GetString() == "NODE-A").GetProperty("displayName").GetString());

        await PostAsync("/api/agent/check", """{"hostname":"OTHER-PC","allowPending":true}""");
        using var reject = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/OTHER-PC/reject");
        Assert.Equal(HttpStatusCode.NoContent, reject.StatusCode);
        using var rejectAgain = await admin.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/OTHER-PC/reject");
        Assert.Equal(HttpStatusCode.NotFound, rejectAgain.StatusCode);

        using var remove = await admin.SendJsonAsync(HttpMethod.Delete, "/api/admin/machines/NODE-A");
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
        Assert.DoesNotContain((await admin.GetFromJsonAsync<JsonElement>("/api/nodes")).EnumerateArray(), entry => entry.GetProperty("hostname").GetString() == "NODE-A");
        Assert.Equal(HttpStatusCode.Forbidden, await PostAsync("/api/ingest", TestData.Json(TestData.Sample())));
    }

    [Fact]
    public async Task AdministratorCanSetPerMachineAlertLevels()
    {
        using var admin = await AdminAsync();
        using var save = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NODE-A/alerts", new { cpuRaisePercent = 70, memoryRaisePercent = (double?)null, driveRaisePercent = 90 });
        Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
        var manage = await admin.GetFromJsonAsync<JsonElement>("/api/admin/manage");
        var machine = manage.GetProperty("machines").EnumerateArray().Single(entry => entry.GetProperty("name").GetString() == "NODE-A");
        Assert.Equal(70, machine.GetProperty("alerts").GetProperty("cpuRaisePercent").GetDouble());

        // The dashboard colors each card's bars against that computer's own levels.
        var nodes = await admin.GetFromJsonAsync<JsonElement>("/api/nodes");
        var levels = nodes.EnumerateArray().Single(entry => entry.GetProperty("hostname").GetString() == "NODE-A").GetProperty("alertLevels");
        Assert.Equal(70, levels.GetProperty("cpuPercent").GetDouble());
        Assert.Equal(90, levels.GetProperty("drivePercent").GetDouble());

        using var tooLow = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NODE-A/alerts", new { cpuRaisePercent = 3 });
        Assert.Equal(HttpStatusCode.BadRequest, tooLow.StatusCode);
        using var missing = await admin.SendJsonAsync(HttpMethod.Put, "/api/admin/machines/NOPE-PC/alerts", new { cpuRaisePercent = 70 });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task OnlyAdministratorsSeeOrChangeMachines()
    {
        using var anonymous = _factory.CookieClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/manage")).StatusCode);
        using var approve = await anonymous.SendJsonAsync(HttpMethod.Post, "/api/admin/machines/NEW-PC/approve", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, approve.StatusCode);
    }

    [Fact]
    public void PendingListIsCappedAndIgnoresOddNames()
    {
        var registry = new MachineRegistry(null, new Dictionary<string, string>(), TimeProvider.System);
        for (var index = 0; index < MachineRegistry.MaxPending; index++)
            Assert.True(registry.RecordPending($"PC-{index}", null));
        Assert.False(registry.RecordPending("ONE-TOO-MANY", null));
        Assert.True(registry.RecordPending("PC-1", null));
        Assert.False(new MachineRegistry(null, new Dictionary<string, string>(), TimeProvider.System).RecordPending("bad name<script>", null));
        Assert.Equal(MachineRegistry.MaxPending, registry.Pending.Count);
    }

    [Fact]
    public void RegistryKeepsChangesAndRemovedConfigMachinesStayRemoved()
    {
        var path = Path.Combine(_factory.DataDirectory, "machines-unit.json");
        var configured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["FROM-CONFIG"] = "HyperV", ["ALSO-CONFIG"] = "General" };
        var registry = new MachineRegistry(path, configured, TimeProvider.System);
        Assert.Equal(2, registry.Machines.Count);
        Assert.True(registry.Remove("also-config"));
        Assert.True(registry.RecordPending("MIRUKU-HP-SERVER", "MIRUKU-HP-SERVER"));
        Assert.NotNull(registry.Approve("MIRUKU-HP-SERVE", "Home server"));

        var reloaded = new MachineRegistry(path, configured, TimeProvider.System);
        Assert.Equal(["FROM-CONFIG", "MIRUKU-HP-SERVE"], reloaded.Machines.Select(machine => machine.Name).Order().ToArray());
        Assert.Equal("Home server", reloaded.Machines.Single(machine => machine.Name == "MIRUKU-HP-SERVE").DisplayName);
        Assert.Equal("HyperV", reloaded.Machines.Single(machine => machine.Name == "FROM-CONFIG").Role);
        Assert.Empty(reloaded.Pending);
    }

    [Fact]
    public async Task FullNameNeedsSchemaVersionTwo()
    {
        var versionOne = TestData.Sample(schemaVersion: 1) with { FullName = "NODE-A-FULL" };
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/ingest", TestData.Json(versionOne)));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync("/api/ingest", TestData.Json(TestData.Sample())));
        Assert.Equal(HttpStatusCode.BadRequest, await PostAsync("/api/ingest",
            TestData.Json(TestData.Sample() with { FullName = new string('x', 300) })));
    }

    [Fact]
    public void RegistryPersistsGroupsAndCustomOrder()
    {
        var path = Path.Combine(_factory.DataDirectory, "machines-order.json");
        var configured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ALPHA"] = "General",
            ["BETA"] = "General",
            ["GAMMA"] = "General"
        };
        var registry = new MachineRegistry(path, configured, TimeProvider.System);
        Assert.True(registry.Update("ALPHA", "Main PC", "Desktops"));
        Assert.True(registry.Update("GAMMA", "Home Server", "Servers"));
        registry.Reorder(["GAMMA", "ALPHA", "BETA"]);

        var reloaded = new MachineRegistry(path, configured, TimeProvider.System);
        Assert.Equal(["GAMMA", "ALPHA", "BETA"], reloaded.Machines.Select(m => m.Name).ToArray());
        Assert.Equal("Servers", reloaded.Machines[0].Group);
        Assert.Equal("Desktops", reloaded.Machines[1].Group);
        Assert.Null(reloaded.Machines[2].Group);
    }
}