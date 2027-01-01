extern alias AgentApp;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentApp::ServerPulse.Agent;
using ServerPulse.Contracts;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class PowerTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 1, 15);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("serverpulse-power-");
    private readonly FakeTimeProvider _clock = new(TestData.Start);

    public void Dispose() => _directory.Delete(recursive: true);

    private PowerSettings Settings() => new(Path.Combine(_directory.FullName, "power.json"), _clock);

    private PowerHistory History(PowerSettings settings, int days = 1825) =>
        new(Path.Combine(_directory.FullName, "test.db"), days, settings, _clock, NullLogger.Instance);

    private static MetricSample Sample(double? cpu, params GpuMetrics[] gpus)
    {
        var sample = TestData.Sample(schemaVersion: 5);
        return sample with { Cpu = sample.Cpu with { PowerWatts = cpu }, Gpus = gpus.Length == 0 ? null : gpus };
    }

    private static GpuMetrics Gpu(string name, double? watts, string id = "0") => new(id, name, 10, 1, 8, 0, null, PowerWatts: watts);

    private static NodeStatus Node(string hostname = "NODE-A", MetricSample? latest = null, string status = "ONLINE") => new(hostname, "General", status, null, latest);

    /// <summary>One hour of reports, five seconds apart.</summary>
    private void Hour(PowerHistory history, MetricSample sample, string hostname = "NODE-A")
    {
        for (var index = 0; index <= 720; index++)
        {
            history.Record(hostname, _clock.GetUtcNow(), sample);
            if (index < 720)
                _clock.Advance(TimeSpan.FromSeconds(5));
        }
    }

    private static PowerSettingsRequest Price(double? price, bool past = false, params ComputerPowerView[] computers) => new("¥", price, computers, past);

    [Fact]
    public void TheEnergyMeterAddsUpSocketsAndIgnoresTheirParts()
    {
        // 100 W for five seconds are 500 J, and one picowatt-hour is 3.6e-9 J.
        const long fiveHundredJoules = 138_888_888_889;
        var before = EnergyMeter.Packages([("RAPL_Package0_PKG", 1000), ("RAPL_Package1_PKG", 2000), ("RAPL_Package0_PP0", 900), ("_Total", 5000), ("RAPL_Package2_PKG", 0)]);
        Assert.Equal(["RAPL_Package0_PKG", "RAPL_Package1_PKG"], before.Keys);
        var now = before.ToDictionary(row => row.Key, row => row.Value + fiveHundredJoules);
        Assert.Equal(200, EnergyMeter.Watts(before, now, 5));
        Assert.Null(EnergyMeter.Watts([], now, 5));
        Assert.Null(EnergyMeter.Watts(now, before, 5));
        Assert.Null(EnergyMeter.Watts(before, before, 5));
        Assert.Null(EnergyMeter.Watts(before, now, 0));
    }

    [Fact]
    public async Task ProcessorPowerNeedsSchemaFive()
    {
        var sample = Sample(85.5);
        static ValueTask<MetricSample?> Read(MetricSample value) => MetricJson.ReadIngestAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(TestData.Json(value))), CancellationToken.None);
        Assert.Equal(85.5, (await Read(sample))!.Cpu.PowerWatts);
        Assert.Null(MetricValidation.Validate(sample));
        Assert.NotNull(MetricValidation.Validate(sample with { SchemaVersion = 4 }));
        await Assert.ThrowsAsync<JsonException>(async () => await Read(sample with { SchemaVersion = 4 }));
        Assert.NotNull(MetricValidation.Validate(Sample(-1)));
        Assert.NotNull(MetricValidation.Validate(Sample(10001)));
        // What an older Hub gets has no trace of the new field.
        var older = MetricJson.ToVersionFour(sample);
        Assert.Null(MetricValidation.Validate(older));
        Assert.DoesNotContain("powerWatts", TestData.Json(older));
    }

    [Fact]
    public async Task AnAgentKeepsReportingToAnOlderHubAndNoticesItsUpdate()
    {
        var hubVersion = 4;
        List<int> sent = [];
        var sender = new SampleSender((sample, _) =>
        {
            sent.Add(sample.SchemaVersion);
            return Task.FromResult(sample.SchemaVersion > hubVersion ? HttpStatusCode.BadRequest : HttpStatusCode.NoContent);
        }, _clock, NullLogger.Instance);

        Assert.Equal(HttpStatusCode.NoContent, await sender.SendAsync(Sample(50), default));
        Assert.Equal(HttpStatusCode.NoContent, await sender.SendAsync(Sample(50), default));
        Assert.Equal([5, 4, 4], sent);

        hubVersion = 5;
        _clock.Advance(SampleSender.RetryAfter);
        await sender.SendAsync(Sample(50), default);
        await sender.SendAsync(Sample(50), default);
        Assert.Equal([5, 4, 4, 5, 5], sent);
    }

    [Theory]
    [InlineData("Intel(R) UHD Graphics 770", true)]
    [InlineData("Intel(R) Arc(TM) Graphics", true)]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", false)]
    [InlineData("Intel(R) Arc(TM) Pro B50 Graphics", false)]
    [InlineData("AMD Radeon(TM) Graphics", true)]
    [InlineData("AMD Radeon(TM) 780M Graphics", true)]
    [InlineData("AMD Radeon(TM) RX Vega 11 Graphics", true)]
    [InlineData("AMD Radeon RX 9070 XT", false)]
    [InlineData("AMD Radeon RX 7600M XT", false)]
    [InlineData("NVIDIA GeForce RTX 4070", false)]
    public void GraphicsInsideTheProcessorAreNotCountedTwice(string name, bool builtIn)
    {
        Assert.Equal(builtIn ? null : 30d, ChartPower.From(Sample(60, Gpu(name, 30)))!.GpuWatts);
        // Without a processor reading nothing is counted twice.
        Assert.Equal(30, ChartPower.From(Sample(null, Gpu(name, 30)))!.GpuWatts);
    }

    [Fact]
    public void PowerIsMissingOnlyWhenNothingReportsIt()
    {
        Assert.Null(ChartPower.From(Sample(null, Gpu("NVIDIA GeForce GT 710", null))));
        Assert.Equal(new ChartPower(40, null), ChartPower.From(Sample(40)));
        Assert.Equal(75, ChartPower.From(Sample(40, Gpu("NVIDIA A", 20), Gpu("NVIDIA B", 15, "1")))!.Total);
    }

    [Fact]
    public void AnHourAtAHundredWattsIsATenthOfAKilowattHourInMemoryAndInTheDatabase()
    {
        var settings = Settings();
        Assert.True(settings.Change(Price(30, false, new ComputerPowerView("NODE-A", 50, null))));
        var history = History(settings);
        var sample = Sample(60, Gpu("NVIDIA GeForce RTX 4070", 40));
        Hour(history, sample);
        for (var pass = 0; pass < 3; pass++)
        {
            var report = history.Report("7d", null, [Node(latest: sample)])!;
            var computer = Assert.Single(report.Computers);
            Assert.Equal(150, computer.NowWatts);
            Assert.Equal(150, computer.AverageWatts);
            Assert.Equal(new PowerAmount(0.15, 4.5), report.Today);
            Assert.Equal(new PowerAmount(0.15, 4.5), computer.Total);
            Assert.Equal(7, report.Bars.Length);
            Assert.Equal(new PowerBar(Today, 0.06, 0.04, 0.05, 4.5), report.Bars[^1]);
            Assert.Equal(Today, report.Since);
            if (pass == 0)
                history.Flush();
            else
                history = History(settings);
        }
        Hour(history, sample);
        history.Flush();
        Assert.Equal(0.3, history.Report("30d", "node-a", [])!.Total.Kwh);
        Assert.Equal(0, history.Report("30d", "NODE-B", [])!.Total.Kwh);
    }

    [Fact]
    public void TimeWithoutReportsIsNotCounted()
    {
        var history = History(Settings());
        history.Record("NODE-A", _clock.GetUtcNow(), Sample(100));
        _clock.Advance(TimeSpan.FromHours(8));
        history.Record("NODE-A", _clock.GetUtcNow(), Sample(100));
        // The clock of the Hub was set back.
        history.Record("NODE-A", _clock.GetUtcNow().AddMinutes(-5), Sample(100));
        Assert.Equal(0, history.Report("7d", null, [])!.Total.Kwh);
    }

    [Fact]
    public void ANewPriceLeavesPastDaysAloneUnlessAsked()
    {
        var settings = Settings();
        var history = History(settings);
        Hour(history, Sample(1000));
        Assert.Null(history.Report("7d", null, [])!.Total.Cost);
        // The first price also covers the days from before there was one.
        Assert.True(settings.Change(Price(20)));
        _clock.Advance(TimeSpan.FromDays(1));
        Hour(history, Sample(1000));
        Assert.Equal(40, history.Report("7d", null, [])!.Total.Cost);

        Assert.True(settings.Change(Price(30)));
        Assert.Equal(50, history.Report("7d", null, [])!.Total.Cost);
        // Changed again on the same day: only the last one counts. It is still known after a restart.
        Assert.True(settings.Change(Price(35)));
        history = History(Settings());
        history.Flush();
        Assert.Equal(20, PowerSettings.PriceOn(Settings().Current.Prices, Today));
        Assert.Equal(35, PowerSettings.PriceOn(Settings().Current.Prices, Today.AddDays(1)));

        Assert.True(settings.Change(Price(40, past: true)));
        Assert.Equal([new PricePeriod(null, 40)], settings.Current.Prices!);
    }

    [Fact]
    public void AComputerCanHaveItsOwnPrice()
    {
        var settings = Settings();
        var history = History(settings);
        Assert.True(settings.Change(Price(20)));
        Hour(history, Sample(1000));
        Hour(history, Sample(1000), "NODE-B");
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.True(settings.Change(Price(20, false, new ComputerPowerView("NODE-B", 0, 50))));
        Hour(history, Sample(1000), "NODE-B");
        var report = history.Report("7d", null, [])!;
        Assert.Equal(20, report.Computers.Single(computer => computer.Hostname == "NODE-A").Total.Cost);
        Assert.Equal(70, report.Computers.Single(computer => computer.Hostname == "NODE-B").Total.Cost);
        // Back to the shared price; a request without a computer does not touch it.
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.True(settings.Change(Price(20, false, new ComputerPowerView("node-b", 5, null))));
        Assert.True(settings.Change(Price(20)));
        var saved = Assert.Single(settings.View().Computers);
        Assert.Equal((5d, (double?)null), (saved.RestWatts, saved.Price));
        Assert.Equal(50, PowerSettings.PriceOn(settings.Current.Computers![0].Prices, Today.AddDays(1)));
    }

    [Fact]
    public void MonthsAreAddedUpAndOldDaysRemoved()
    {
        var settings = Settings();
        _clock.SetUtcNow(new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero));
        var history = History(settings, days: 400);
        Hour(history, Sample(1000));
        _clock.SetUtcNow(new DateTimeOffset(2026, 2, 1, 10, 0, 0, TimeSpan.Zero));
        Hour(history, Sample(1000));
        _clock.SetUtcNow(new DateTimeOffset(2026, 2, 28, 10, 0, 0, TimeSpan.Zero));
        Hour(history, Sample(1000));
        history.Flush();
        _clock.SetUtcNow(TestData.Start.AddYears(1));
        var report = history.Report("12m", null, [])!;
        Assert.Equal(12, report.Bars.Length);
        Assert.Equal((new DateOnly(2026, 2, 1), 2d), (report.Bars[0].From, report.Bars[0].CpuKwh));
        Assert.Equal(new DateOnly(2026, 1, 31), report.Since);
        _clock.SetUtcNow(new DateTimeOffset(2027, 3, 8, 10, 0, 0, TimeSpan.Zero));
        Hour(history, Sample(1));
        history.Flush();
        Assert.Equal(new DateOnly(2026, 2, 1), history.Report("12m", null, [])!.Since);
        Assert.Null(history.Report("1y", null, []));
    }

    [Fact]
    public void ComputersWithoutReadingsAreNamedInsteadOfShownAsZero()
    {
        var settings = Settings();
        Assert.True(settings.Change(Price(null, false, new ComputerPowerView("NODE-C", 25, null))));
        var report = History(settings).Report("30d", null, [Node(latest: TestData.Sample()), Node("NODE-C", TestData.Sample("NODE-C")), Node("NODE-D", Sample(50), "OFFLINE")])!;
        Assert.Equal(["NODE-A", "NODE-D"], report.NotMeasured);
        var estimated = Assert.Single(report.Computers);
        Assert.Equal((25d, false, false), (estimated.NowWatts, estimated.HasCpu, estimated.HasGpu));
        Assert.Equal(25, report.NowWatts);
    }

    [Fact]
    public void DamagedPricesDoNotStopTheHub()
    {
        var path = Path.Combine(_directory.FullName, "power.json");
        File.WriteAllText(path, "{ broken");

        var settings = new PowerSettings(path, TimeProvider.System);

        Assert.Null(settings.View().Price);
        Assert.Equal("{ broken", File.ReadAllText(path + ".bad"));
        Assert.True(settings.Change(new PowerSettingsRequest("¥", 31, null)));
        Assert.Equal(31, new PowerSettings(path, TimeProvider.System).View().Price);
    }

    [Fact]
    public void ImpossibleSettingsAreRefused()
    {
        var settings = Settings();
        Assert.False(settings.Change(Price(-1)));
        Assert.False(settings.Change(Price(double.NaN)));
        Assert.False(settings.Change(new PowerSettingsRequest("dollars", 1, null)));
        Assert.False(settings.Change(Price(1, false, new ComputerPowerView("NODE-A", -5, null))));
        Assert.Null(settings.Current.Prices);
    }

    [Fact]
    public async Task AdministratorsSetPricesAndViewersSeeCosts()
    {
        using var factory = new HubFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/power?period=1y")).StatusCode);
        var change = new { currency = "¥", price = 31, computers = new[] { new { name = "NODE-A", restWatts = 40, price = (double?)null } } };
        client.DefaultRequestHeaders.Add("X-ServerPulse-Request", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync("/api/admin/power", change)).StatusCode);

        var code = File.ReadAllText(Path.Combine(factory.DataDirectory, "setup-code.txt")).Trim();
        (await client.PostAsJsonAsync("/api/auth/setup", new { code, name = "boss", password = "correct horse battery" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync("/api/admin/power", change)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/admin/power", new { price = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync("/api/admin/power", new { price = 1, computers = new[] { new { name = "NOBODY", restWatts = 1 } } })).StatusCode);
        var manage = await client.GetFromJsonAsync<JsonElement>("/api/admin/manage");
        Assert.Equal(31, manage.GetProperty("power").GetProperty("price").GetDouble());

        using (var ingest = new HttpRequestMessage(HttpMethod.Post, "/api/ingest") { Content = new StringContent(TestData.Json(Sample(60)), System.Text.Encoding.UTF8, "application/json") })
        {
            ingest.Headers.Add("X-Api-Key", HubFactory.ApiKey);
            Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(ingest)).StatusCode);
        }
        await client.PostAsync("/api/auth/logout", null);
        var report = await client.GetFromJsonAsync<JsonElement>("/api/power?period=30d");
        Assert.Equal(100, report.GetProperty("nowWatts").GetDouble());
        Assert.Equal("¥", report.GetProperty("currency").GetString());
        Assert.Equal(30, report.GetProperty("bars").GetArrayLength());
    }

    [Fact]
    public async Task WithoutHistoryThereIsNoPowerPage()
    {
        using var factory = new HubFactory(settings: new Dictionary<string, string> { ["Hub:History:Enabled"] = "false" });
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/power?period=30d")).StatusCode);
    }
}
