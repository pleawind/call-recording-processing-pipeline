using Dapper;
using CallPipeline.Core;
using Npgsql;

namespace CallPipeline.Infrastructure.Queue;

public sealed record ClaimedRecording(string TenantId, string Id, string Step, int Attempts);

// Every update below is guarded by "locked_by = @workerId": a worker whose lease expired
// and was taken over can no longer change the recording.
public sealed class RecordingQueue(NpgsqlDataSource dataSource)
{
    private readonly Database _db = new(dataSource);

    // Returns null when there is nothing to do right now.
    public async Task<ClaimedRecording?> ClaimNextAsync(string workerId, TimeSpan lease, CancellationToken ct = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<ClaimedRecording>("""
            SELECT tenant_id AS TenantId, id AS Id, step AS Step, attempts AS Attempts
            FROM claim_next_recording(@workerId, @lease)
            """, new { workerId, lease });
    }

    // Moves to the next step and stores the result in one transaction.
    // Returns false if the lease was lost; then nothing is stored.
    public Task<bool> CompleteStepAsync(ClaimedRecording job, string workerId, SaveResult save, CancellationToken ct = default) =>
        _db.InTenantAsync(job.TenantId, async (c, tx) =>
        {
            var next = Pipeline.NextAfter(job.Step);
            var owned = await c.ExecuteAsync("""
                UPDATE recordings
                SET step = @next,
                    status = CASE WHEN @next = 'done' THEN 'done' ELSE 'pending' END,
                    attempts = 0, last_error = NULL, next_attempt_at = now(),
                    locked_by = NULL, locked_until = NULL, updated_at = now()
                WHERE id = @Id AND step = @Step AND status = 'processing' AND locked_by = @workerId
                """, new { next, job.Id, job.Step, workerId }, tx);
            if (owned == 0)
                return false;

            await save(c, tx);
            return true;
        }, ct);

    // retryAfter = null means give up: the recording becomes failed and waits for reprocess.
    public Task<bool> RecordFailureAsync(
        ClaimedRecording job, string workerId, string error, TimeSpan? retryAfter, CancellationToken ct = default) =>
        _db.InTenantAsync(job.TenantId, async (c, tx) => await c.ExecuteAsync("""
            UPDATE recordings
            SET status = CASE WHEN @retry THEN 'pending' ELSE 'failed' END,
                next_attempt_at = now() + @delay,
                last_error = @error,
                locked_by = NULL, locked_until = NULL, updated_at = now()
            WHERE id = @Id AND status = 'processing' AND locked_by = @workerId
            """, new { job.Id, workerId, error, retry = retryAfter is not null, delay = retryAfter ?? TimeSpan.Zero }, tx) == 1,
            ct);

    // The service asked us to wait: the recording goes back to the queue without using up an attempt.
    public Task<bool> PostponeAsync(
        ClaimedRecording job, string workerId, string error, TimeSpan delay, CancellationToken ct = default) =>
        _db.InTenantAsync(job.TenantId, async (c, tx) => await c.ExecuteAsync("""
            UPDATE recordings
            SET status = 'pending', attempts = attempts - 1, next_attempt_at = now() + @delay,
                last_error = @error, locked_by = NULL, locked_until = NULL, updated_at = now()
            WHERE id = @Id AND status = 'processing' AND locked_by = @workerId
            """, new { job.Id, workerId, error, delay }, tx) == 1,
            ct);


    public Task<bool> ExtendLeaseAsync(ClaimedRecording job, string workerId, TimeSpan lease, CancellationToken ct = default) =>
        _db.InTenantAsync(job.TenantId, async (c, tx) => await c.ExecuteAsync("""
            UPDATE recordings SET locked_until = now() + @lease, updated_at = now()
            WHERE id = @Id AND status = 'processing' AND locked_by = @workerId
            """, new { job.Id, workerId, lease }, tx) == 1,
            ct);

    // Puts failed recordings back in the queue at the step they failed in; earlier steps are not repeated.
    public Task<IReadOnlyList<string>> ReprocessFailedAsync(
        string tenantId, string? recordingId = null, CancellationToken ct = default) =>
        _db.InTenantAsync(tenantId, async (c, tx) => (IReadOnlyList<string>)(await c.QueryAsync<string>("""
            UPDATE recordings
            SET status = 'pending', attempts = 0, next_attempt_at = now(), updated_at = now()
            WHERE status = 'failed' AND (@recordingId::text IS NULL OR id = @recordingId)
            RETURNING id
            """, new { recordingId }, tx)).ToList(), ct);
}
