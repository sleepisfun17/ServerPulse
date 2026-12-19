using System.Threading.Channels;
using ServerPulse.Agent;
using ServerPulse.Contracts;

// "ServerPulse.Agent.exe --probe" prints what this computer can report (GPUs, physical drives) without a Hub. Run it as an administrator.
if (args.Contains("--probe", StringComparer.OrdinalIgnoreCase))
    return Probe.Run();

AgentInvocation invocation;
try
{
    invocation = AgentInvocation.Parse(args);
}
catch (ArgumentException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

HostApplicationBuilder builder;
AgentSettings settings;
try
{
    builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = invocation.ConfigFile is null ? invocation.HostArguments : null,
        ContentRootPath = AppContext.BaseDirectory,
        DisableDefaults = invocation.ConfigFile is not null
    });
    if (invocation.ConfigFile is { } configFile)
    {
        builder.Configuration.AddJsonFile(configFile, optional: false, reloadOnChange: false)
            .AddEnvironmentVariables()
            .AddCommandLine(invocation.HostArguments);
    }

    settings = builder.Configuration.GetSection("Agent").Get<AgentSettings>() ?? new AgentSettings();
}
catch (Exception exception) when (invocation.CheckMode &&
    exception is ArgumentException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("Could not load Agent settings. Check appsettings.json and configuration overrides.");
    return 1;
}

HubEndpoints endpoints;
try
{
    endpoints = settings.ValidateAndGetHubEndpoints();
}
catch (InvalidOperationException exception) when (invocation.CheckMode)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

if (invocation.CheckMode)
    return await HubClient.CheckAsync(settings, endpoints.CheckUrl);

builder.Services.AddWindowsService(options => options.ServiceName = "ServerPulse.Agent");
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(endpoints);
builder.Services.AddSingleton(_ => Channel.CreateBounded<MetricSample>(new BoundedChannelOptions(1)
{
    SingleReader = true,
    SingleWriter = true,
    FullMode = BoundedChannelFullMode.DropOldest
}));
builder.Services.AddSingleton<RoleSnapshots>();
builder.Services.AddSingleton<ExtraSnapshots>();
builder.Services.AddSingleton<WindowsMetrics>();
builder.Services.AddHostedService<SamplingWorker>();
builder.Services.AddHostedService<PublishingWorker>();
builder.Services.AddHostedService<UpdateWorker>();
if (settings.EnableHyperV)
    builder.Services.AddHostedService<HyperVWorker>();
if (settings.EnableSqlMetrics || settings.EnableFileServerMetrics)
    builder.Services.AddHostedService<CounterRoleWorker>();
if (settings.EnableThermalMetrics)
    builder.Services.AddHostedService<ThermalWorker>();
if (settings.EnableGpuMetrics)
    builder.Services.AddHostedService<GpuWorker>();
if (settings.EnableHardwareSensors)
    builder.Services.AddHostedService<HardwareWorker>();
if (settings.EnablePhysicalDiskMetrics)
    builder.Services.AddHostedService<PhysicalDiskWorker>();

using var host = builder.Build();
await host.RunAsync();
return Environment.ExitCode;
