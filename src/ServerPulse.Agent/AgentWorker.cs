using Microsoft.Extensions.Hosting.WindowsServices;

namespace ServerPulse.Agent;

internal abstract class AgentWorker(ILogger logger) : BackgroundService
{
    protected ILogger Logger { get; } = logger;

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            try
            {
                Logger.LogCritical(exception, "Fatal error in {Worker}.", GetType().Name);
            }
            finally
            {
                // On .NET 10, stopping the host alone can return success after a worker fault.
                if (WindowsServiceHelpers.IsWindowsService())
                    Environment.Exit(1);
                Environment.ExitCode = 1;
            }
            throw;
        }
    }

    protected abstract Task RunAsync(CancellationToken stoppingToken);
}
