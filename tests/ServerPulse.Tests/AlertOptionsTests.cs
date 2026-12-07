using Microsoft.Extensions.Configuration;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public class AlertOptionsTests
{
    private static AlertOptions Bind(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build().Get<AlertOptions>() ?? new AlertOptions();

    [Fact]
    public void PartialConfigurationKeepsTheOtherDefaults()
    {
        var options = Bind(("Cpu:RaisePercent", "95"), ("Memory:RaiseAfterSeconds", "10"));

        options.Validate();
        Assert.Equal((95, 80, 60, 30), (options.Cpu.RaisePercent, options.Cpu.ClearPercent,
            options.Cpu.RaiseAfterSeconds, options.Cpu.ClearAfterSeconds));
        Assert.Equal((90, 85, 10), (options.Memory.RaisePercent, options.Memory.ClearPercent,
            options.Memory.RaiseAfterSeconds));
        Assert.Equal((15, 60, 2),
            (options.OfflineAfterSeconds, options.StartupGraceSeconds, options.ServiceStoppedReadings));
    }

    [Theory]
    [InlineData("OfflineAfterSeconds", "1")]
    [InlineData("StartupGraceSeconds", "-1")]
    [InlineData("Cpu:ClearPercent", "85")]
    [InlineData("Cpu:RaiseAfterSeconds", "-1")]
    [InlineData("Drive:RaisePercent", "100")]
    [InlineData("Drive:ClearPercent", "-1")]
    [InlineData("Memory:ClearPercent", "NaN")]
    [InlineData("ServiceStoppedReadings", "0")]
    public void InvalidValuesFailValidation(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => Bind((key, value)).Validate());
}
