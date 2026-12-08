using CallPipeline.Infrastructure.Queue;

namespace CallPipeline.Worker;

public sealed class Worker(JobRunner runner, ILogger<Worker> logger) : BackgroundService
{
    private readonly string _workerId = $"{Environment.MachineName}-{Environment.ProcessId}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Worker {WorkerId} started", _workerId);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await runner.RunOnceAsync(_workerId, stoppingToken))
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutting down: the while condition ends the loop.
            }
            catch (Exception ex)
            {
                // e.g. database unreachable: wait and try again instead of crashing the worker.
                logger.LogError(ex, "Worker loop error");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
