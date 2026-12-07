using System.Security;
using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace ServerPulse.Hub;

internal sealed record HistoryLocation(string Path);

internal sealed class HistoryPersistence(NodeStore store, HistoryLocation location, TimeProvider clock,
    ILogger<HistoryPersistence> logger) : RecoverableHubWorker(logger)
{
    private const int MaximumFileBytes = 32 * 1024 * 1024;
    private readonly SemaphoreSlim _writer = new(1);
    private bool? _healthy;
    private long _savedRevision;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var path = PreparePath();
            try
            {
                await using var input = File.OpenRead(path);
                if (input.Length > MaximumFileBytes)
                    throw new InvalidDataException("The hourly history file is larger than the supported limit.");

                var checkpoint = await JsonSerializer.DeserializeAsync(input, HubJson.Context.HourlyCheckpoint, cancellationToken);
                if (checkpoint is not { Version: 1, Nodes: not null })
                    throw new InvalidDataException("The hourly history file has an unsupported format.");

                store.RestoreHourlyCheckpoint(checkpoint);
            }
            catch (FileNotFoundException)
            {
                // The first checkpoint creates the history file on a new deployment.
            }
            ReportHealthy();
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            ReportFailure(exception);
        }
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!cancellationToken.IsCancellationRequested)
            await CheckpointAsync(cancellationToken);
    }

    protected override async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        var lastCheckpoint = clock.GetTimestamp();
        var lastHour = HourlyHistory.HourStart(clock.GetUtcNow());
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var now = clock.GetTimestamp();
            var hour = HourlyHistory.HourStart(clock.GetUtcNow());
            if (hour != lastHour || clock.GetElapsedTime(lastCheckpoint, now) >= TimeSpan.FromMinutes(1))
            {
                lastCheckpoint = now;
                lastHour = hour;
                await CheckpointAsync(stoppingToken);
            }
        }
    }

    private async Task CheckpointAsync(CancellationToken cancellationToken)
    {
        await _writer.WaitAsync(cancellationToken);
        try
        {
            var snapshot = store.CaptureHourlyCheckpoint(_savedRevision);
            if (snapshot is null)
                return;

            var path = PreparePath();
            var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous))
                {
                    await JsonSerializer.SerializeAsync(output, snapshot.Checkpoint, HubJson.Context.HourlyCheckpoint,
                        cancellationToken);
                    output.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, path, overwrite: true);
                _savedRevision = snapshot.Revision;
                ReportHealthy();
            }
            finally
            {
                TryDeleteTemporary(temporaryPath);
            }
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            ReportFailure(exception);
        }
        finally
        {
            _writer.Release();
        }
    }

    private string PreparePath()
    {
        var path = Path.GetFullPath(location.Path, AppContext.BaseDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new IOException("The history path needs a file name."));
        return path;
    }

    private void ReportHealthy()
    {
        if (_healthy == false)
            logger.LogInformation("Hourly history storage is available again.");
        _healthy = true;
        store.UpdateHistoryStorage(true);
    }

    private void ReportFailure(Exception exception)
    {
        if (_healthy != false)
            logger.LogWarning(exception, "Hourly history storage is unavailable. Hourly summaries will stay in memory.");
        _healthy = false;
        store.UpdateHistoryStorage(false);
    }

    private static void TryDeleteTemporary(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // The existing checkpoint remains available if a temporary file cannot be removed.
        }
    }

    private static bool IsStorageFailure(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException or JsonException;
}

internal abstract class RecoverableHubWorker(ILogger logger) : BackgroundService
{
    protected abstract Task RunWorkerAsync(CancellationToken stoppingToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunWorkerAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // A normal shutdown returns a successful service exit code.
        }
        catch (Exception exception)
        {
            try
            {
                logger.LogCritical(exception, "A Hub background worker failed unexpectedly.");
            }
            finally
            {
                if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService())
                    Environment.Exit(1);
                Environment.ExitCode = 1;
            }
            throw;
        }
    }
}
