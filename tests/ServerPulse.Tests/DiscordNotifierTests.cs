using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public class DiscordNotifierTests
{
    private static readonly Uri Webhook = new("https://discord.com/api/webhooks/1/token");

    private sealed class FakeHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Func<HttpResponseMessage>> _responses = new(responses);

        public ConcurrentQueue<(string Body, long At)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Enqueue((body, Stopwatch.GetTimestamp()));
            return _responses.TryDequeue(out var response) ? response() : new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        public async Task WaitForRequestsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Requests.Count < count)
                await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class WarningCounter : ILogger<DiscordNotifier>
    {
        public int Warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.DoesNotContain("token", formatter(state, exception));
            if (logLevel == LogLevel.Warning)
                Interlocked.Increment(ref Warnings);
        }
    }

    private static DiscordNotifier Create(FakeHandler handler, ILogger<DiscordNotifier>? logger = null) =>
        new(Webhook, handler, TimeProvider.System, logger ?? NullLogger<DiscordNotifier>.Instance,
            batchWindow: TimeSpan.FromMilliseconds(50), retryDelay: TimeSpan.FromMilliseconds(10));

    private static AlertTransition Transition(string action = "raised", string type = "highCpu", string? subject = null) =>
        new(action, new ActiveAlert("id", "SERVER-VM", type, subject, TestData.Start), TestData.Start);

    private static JsonElement[] Embeds(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("embeds").EnumerateArray().ToArray();

    [Fact]
    public async Task TransitionsAreBatchedTenPerMessage()
    {
        var handler = new FakeHandler();
        using var notifier = Create(handler);
        notifier.Enqueue(Transition());
        notifier.Enqueue(Transition("recovered", "driveCapacity", "C:"));
        for (var index = 0; index < 10; index++)
            notifier.Enqueue(Transition());

        await notifier.StartAsync(CancellationToken.None);
        await handler.WaitForRequestsAsync(2);
        await notifier.StopAsync(CancellationToken.None);

        var messages = handler.Requests.Select(request => Embeds(request.Body)).ToArray();
        Assert.Equal([10, 2], messages.Select(embeds => embeds.Length));
        var raised = messages[0][0];
        Assert.Equal("SERVER-VM: High CPU raised", raised.GetProperty("title").GetString());
        var recovered = messages[0][1];
        Assert.Equal("SERVER-VM: Drive capacity recovered", recovered.GetProperty("title").GetString());
        Assert.NotEqual(raised.GetProperty("color").GetInt32(), recovered.GetProperty("color").GetInt32());
        Assert.Equal(["C:", "2026-01-15 10:00:00 UTC"],
            recovered.GetProperty("fields").EnumerateArray().Select(field => field.GetProperty("value").GetString()));
    }

    [Fact]
    public async Task RateLimitWaitsForRetryAfterThenResends()
    {
        var handler = new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent("{\"retry_after\":0.3}", Encoding.UTF8, "application/json")
        });
        var logger = new WarningCounter();
        using var notifier = Create(handler, logger);
        notifier.Enqueue(Transition());

        await notifier.StartAsync(CancellationToken.None);
        await handler.WaitForRequestsAsync(2);
        await notifier.StopAsync(CancellationToken.None);

        var requests = handler.Requests.ToArray();
        Assert.Equal(requests[0].Body, requests[1].Body);
        Assert.True(Stopwatch.GetElapsedTime(requests[0].At, requests[1].At) >= TimeSpan.FromMilliseconds(250));
        Assert.Equal(1, logger.Warnings);
    }

    [Fact]
    public async Task PersistentFailureIsDroppedAfterFourAttemptsAndWarnedOnce()
    {
        Func<HttpResponseMessage> error = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        var handler = new FakeHandler(error, error, error, error);
        var logger = new WarningCounter();
        using var notifier = Create(handler, logger);
        notifier.Enqueue(Transition());

        await notifier.StartAsync(CancellationToken.None);
        await handler.WaitForRequestsAsync(4);
        notifier.Enqueue(Transition("recovered"));
        await handler.WaitForRequestsAsync(5);
        await notifier.StopAsync(CancellationToken.None);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Contains("recovered", handler.Requests.Last().Body);
        Assert.Equal(1, logger.Warnings);
    }

    [Fact]
    public async Task RejectedMessageIsNotRetried()
    {
        var handler = new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var notifier = Create(handler);
        notifier.Enqueue(Transition());

        await notifier.StartAsync(CancellationToken.None);
        await handler.WaitForRequestsAsync(1);
        await Task.Delay(200);
        await notifier.StopAsync(CancellationToken.None);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public void StoreHandsTransitionsToTheNotifier()
    {
        var handler = new RecordingNotifier();
        var clock = new FakeTimeProvider(TestData.Start);
        var store = new NodeStore(new Dictionary<string, string> { ["NODE-A"] = "General" }, clock,
            NullLogger<NodeStore>.Instance, notifier: handler, displayNames: new Dictionary<string, string?> { ["NODE-A"] = "Main PC" });

        clock.Advance(TimeSpan.FromSeconds(120));
        store.Sweep(heartbeat: false);

        var transition = Assert.Single(handler.Transitions);
        Assert.Equal(("nodeOffline", "Main PC"), (transition.Alert.Type, transition.Name));
    }

    private sealed class RecordingNotifier : IAlertNotifier
    {
        public List<AlertTransition> Transitions { get; } = [];

        public void Enqueue(AlertTransition transition) => Transitions.Add(transition);
    }

    [Fact]
    public void EmptyWebhookDisablesNotifications()
    {
        using var factory = new HubFactory();

        Assert.IsType<NoAlertNotifier>(factory.Services.GetRequiredService<IAlertNotifier>());
        Assert.DoesNotContain(factory.Services.GetServices<IHostedService>(), service => service is DiscordNotifier);
        Assert.Null(DiscordNotifier.ParseWebhookUrl(null));
        Assert.Null(DiscordNotifier.ParseWebhookUrl("  "));
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/1/token")]
    [InlineData("https://discordapp.com/api/webhooks/1/token")]
    public void DiscordWebhookUrlsAreAccepted(string url) => Assert.NotNull(DiscordNotifier.ParseWebhookUrl(url));

    [Theory]
    [InlineData("http://discord.com/api/webhooks/1/token")]
    [InlineData("https://discord.com.example/api/webhooks/1/token")]
    [InlineData("https://user@discord.com/api/webhooks/1/token")]
    [InlineData("https://discord.com:8443/api/webhooks/1/token")]
    [InlineData("https://discord.com/api/webhooks/")]
    [InlineData("https://discord.com/channels/1")]
    [InlineData("not a url")]
    public void OtherWebhookUrlsAreRejected(string url) =>
        Assert.Throws<InvalidOperationException>(() => DiscordNotifier.ParseWebhookUrl(url));
}
