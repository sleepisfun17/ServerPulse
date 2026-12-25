using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace ServerPulse.Tests;

/// <summary>Install-ServerPulse.ps1 -RemoteUpdates, and the address where an Agent reports that it refused an update.</summary>
public sealed class RemoteUpdatesSettingTests : IDisposable
{
    private readonly ScriptSandbox _sandbox = new();
    private string Installed => Path.Combine(_sandbox.ProgramFiles, "ServerPulse", "Agent");
    private string InstalledSettings => Path.Combine(Installed, "appsettings.json");

    public void Dispose() => _sandbox.Dispose();

    [Fact]
    public void ANewAgentGetsTheChosenSetting()
    {
        using var hub = new FakeHub(HttpStatusCode.Unauthorized);
        Install(hub, "-RemoteUpdates Block", existing: false);
        Assert.False(Allowed());
    }

    [Theory]
    [InlineData(null, "", null, false)]          // an old settings file without the entry stays as it is
    [InlineData(null, "Block", false, true)]
    [InlineData(false, "", false, false)]        // an update never turns it back on by itself
    [InlineData(false, "Block", false, false)]
    [InlineData(false, "Allow", true, true)]
    public void AnInstalledAgentKeepsItsSettingUnlessToldOtherwise(bool? before, string option, bool? after, bool restarted)
    {
        using var hub = new FakeHub(HttpStatusCode.Unauthorized);
        Directory.CreateDirectory(Installed);
        File.WriteAllText(Path.Combine(Installed, "ServerPulse.Agent.exe"), "program");
        File.WriteAllText(InstalledSettings, Settings(hub.Url, before));

        var output = Install(hub, option == "" ? "" : "-RemoteUpdates " + option, existing: true);

        Assert.Equal(after, Allowed());
        Assert.Equal(restarted, output.Contains("service was restarted"));
        Assert.Equal("dummy-key", JsonDocument.Parse(File.ReadAllText(InstalledSettings)).RootElement.GetProperty("Agent").GetProperty("ApiKey").GetString());
    }

    [Fact]
    public async Task OnlyAnAgentWithTheKeyCanReportARefusalAndOnlyForAnUpdateItWasSent()
    {
        await using var factory = new HubFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await Post("wrong", new { reason = "signature" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(HubFactory.ApiKey, new { reason = "signature" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(HubFactory.ApiKey, "nonsense"));

        async Task<HttpStatusCode> Post(string key, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/agent/update/problem?hostname=NODE-A") { Content = JsonContent.Create(body) };
            request.Headers.Add("X-Api-Key", key);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }
    }

    private bool? Allowed() =>
        JsonDocument.Parse(File.ReadAllText(InstalledSettings)).RootElement.GetProperty("Agent").TryGetProperty("AllowRemoteUpdates", out var value) ? value.GetBoolean() : null;

    private static string Settings(string url, bool? allowed)
    {
        var agent = new Dictionary<string, object> { ["HubUrl"] = url, ["ApiKey"] = "dummy-key", ["HubCertificateSha256"] = "" };
        if (allowed is { } value) agent["AllowRemoteUpdates"] = value;
        return JsonSerializer.Serialize(new { Agent = agent });
    }

    private string Install(FakeHub hub, string options, bool existing)
    {
        var package = Directory.CreateDirectory(Path.Combine(_sandbox.Root, "package")).FullName;
        File.WriteAllText(Path.Combine(package, "ServerPulse.Agent.exe"), "program");
        File.WriteAllText(Path.Combine(package, "appsettings.json"), Settings(hub.Url, true));
        var script = _sandbox.Prepare("Install-ServerPulse.ps1");
        // The program in the package is not real, so it cannot check its settings.
        File.WriteAllText(script, ScriptSandbox.Replace(File.ReadAllText(script), "    Test-AgentConfiguration $checkExe $settingsPath $serviceOverrides\n", ""), new UTF8Encoding(true));
        var service = existing ? $$"""
            $global:service = @{ Exists = $true; Status = 'Running' }
            function global:Get-CimInstance { [pscustomobject] @{ PathName = '"{{Path.Combine(Installed, "ServerPulse.Agent.exe")}}"'; StartName = 'LocalSystem' } }
            function global:Restart-Service { 'service was restarted' | Out-Host }

            """ : "";
        var (exitCode, output) = _sandbox.Run(service + $"& '{script}' -Component Agent -PublishDirectory '{package}' -InstallDirectory '{Installed}' -ServiceAccount LocalSystem {options} *>&1 | Out-String -Width 4000");
        Assert.True(exitCode == 0, output);
        return output;
    }
}
