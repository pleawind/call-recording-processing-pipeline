using CallPipeline.Core;
using Microsoft.Extensions.Logging;

namespace CallPipeline.Infrastructure.Queue;

public sealed class JobRunner(
    RecordingQueue queue, IEnumerable<IStepHandler> handlers, RetryPolicy retry, ILogger<JobRunner> logger)
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, IStepHandler> _handlers = handlers.ToDictionary(h => h.Step);

    // Claims one recording and runs its current step. Returns false when nothing was due.
    public async Task<bool> RunOnceAsync(string workerId, CancellationToken ct)
    {
        var job = await queue.ClaimNextAsync(workerId, Lease, ct);
        if (job is null)
            return false;

        logger.LogInformation("{Tenant}/{Recording}: {Step} started (attempt {Attempt})",
            job.TenantId, job.Id, job.Step, job.Attempts);

        using var leaseLost = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeat = KeepLeaseAsync(job, workerId, leaseLost);
        try
        {
            if (!_handlers.TryGetValue(job.Step, out var handler))
                throw new PermanentStepException($"no handler for step '{job.Step}'");

            var save = await handler.RunAsync(job, leaseLost.Token);
            if (await queue.CompleteStepAsync(job, workerId, save, ct))
                logger.LogInformation("{Tenant}/{Recording}: {Step} done", job.TenantId, job.Id, job.Step);
            else
                logger.LogWarning("{Tenant}/{Recording}: lease lost during {Step}, result discarded",
                    job.TenantId, job.Id, job.Step);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A clean stop: hand the job back now instead of leaving it until the lease expires.
            await queue.PostponeAsync(job, workerId, $"{job.Step}: worker stopped", TimeSpan.Zero, CancellationToken.None);
            throw;
        }
        catch (RateLimitedException ex) when (!ct.IsCancellationRequested)
        {
            await queue.PostponeAsync(job, workerId, $"{job.Step}: {ex.Message}", ex.RetryAfter, ct);
            logger.LogInformation("{Tenant}/{Recording}: {Step} rate limited, trying again in {Seconds:0}s",
                job.TenantId, job.Id, job.Step, ex.RetryAfter.TotalSeconds);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var retryAfter = ex is not PermanentStepException && job.Attempts < retry.MaxAttempts
                ? retry.DelayFor(job.Attempts, Random.Shared)
                : (TimeSpan?)null;
            await queue.RecordFailureAsync(job, workerId, $"{job.Step}: {ex.Message}", retryAfter, ct);
                logger.LogWarning(ex, "{Tenant}/{Recording}: {Step} attempt {Attempt} failed ({Outcome})",
                job.TenantId, job.Id, job.Step, job.Attempts,
                retryAfter is null ? "giving up" : $"retry in {retryAfter.Value.TotalSeconds:0}s");
        }
        finally
        {
            await leaseLost.CancelAsync();
            await heartbeat;
        }
        return true;
    }

    // Extends the lease while the step runs; cancels the step if another worker took over.
    private async Task KeepLeaseAsync(ClaimedRecording job, string workerId, CancellationTokenSource leaseLost)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Lease / 3, leaseLost.Token);
                if (!await queue.ExtendLeaseAsync(job, workerId, Lease, leaseLost.Token))
                {
                    await leaseLost.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The step finished or the worker is stopping: nothing left to extend.
        }
        catch (Exception ex)
        {
            // Not fatal: if the lease expires another worker takes over, and our late result is rejected.
            logger.LogWarning(ex, "{Tenant}/{Recording}: heartbeat failed", job.TenantId, job.Id);
        }
    }
}
