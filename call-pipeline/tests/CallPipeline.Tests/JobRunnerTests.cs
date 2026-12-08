using Dapper;
using CallPipeline.Core;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Queue;
using Microsoft.Extensions.Logging.Abstractions;

namespace CallPipeline.Tests;

public sealed class JobRunnerTests : IAsyncLifetime
{
    private static readonly RetryPolicy NoDelay = new(3, TimeSpan.Zero, TimeSpan.Zero);

    private readonly PostgresFixture _pg = new();
    private Database _db = null!;

    public async Task InitializeAsync()
    {
        await _pg.InitializeAsync();
        _db = new Database(_pg.AppDataSource);
        await _db.InTenantAsync("callpipeline", async (c, tx) =>
        {
            await c.ExecuteAsync("INSERT INTO tenants (id, name) VALUES ('callpipeline', 'CallPipeline')", transaction: tx);
            await c.ExecuteAsync("""
                INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at)
                VALUES ('callpipeline', 'rec_001', 'x.wav', 'tr', now())
                """, transaction: tx);
        });
    }

    public Task DisposeAsync() => _pg.DisposeAsync();

    [Fact]
    public async Task Runs_every_step_until_done()
    {
        var runner = Runner();

        while (await runner.RunOnceAsync("worker_a", CancellationToken.None)) { }

        Assert.Equal(("done", "done", null), await State());
    }

    [Fact]
    public async Task A_failing_step_is_retried_and_then_continues()
    {
        var runner = Runner(new FakeStep(Pipeline.Transcribe, call => call == 1 ? throw new HttpRequestException("STT 503") : Task.CompletedTask));

        await runner.RunOnceAsync("worker_a", CancellationToken.None);
        Assert.Equal(("pending", "transcribe", "transcribe: STT 503"), await State());

        await runner.RunOnceAsync("worker_a", CancellationToken.None);
        Assert.Equal(("pending", "mask", null), await State());
    }

    [Fact]
    public async Task A_step_that_keeps_failing_ends_as_failed_with_its_reason()
    {
        var runner = Runner(new FakeStep(Pipeline.Transcribe, _ => throw new HttpRequestException("invalid API key")));

        for (var i = 0; i < NoDelay.MaxAttempts; i++)
            await runner.RunOnceAsync("worker_a", CancellationToken.None);

        Assert.Equal(("failed", "transcribe", "transcribe: invalid API key"), await State());
        Assert.False(await runner.RunOnceAsync("worker_a", CancellationToken.None));
    }

    [Fact]
    public async Task A_permanent_error_fails_without_retrying()
    {
        var step = new FakeStep(Pipeline.Transcribe, _ => throw new PermanentStepException("audio file not found"));

        await Runner(step).RunOnceAsync("worker_a", CancellationToken.None);

        Assert.Equal(("failed", "transcribe", "transcribe: audio file not found"), await State());
        Assert.Equal(1, step.Calls);
    }

    [Fact]
    public async Task Rate_limits_do_not_use_up_attempts()
    {
        // NoDelay allows 3 attempts; four rate limits in a row must not fail the recording.
        var transcribe = new FakeStep(Pipeline.Transcribe, call =>
            call <= 4 ? throw new RateLimitedException("slow down", TimeSpan.Zero) : Task.CompletedTask);
        var runner = Runner(transcribe);

        while (await runner.RunOnceAsync("worker_a", CancellationToken.None)) { }

        Assert.Equal(("done", "done", null), await State());
        Assert.Equal(5, transcribe.Calls);
    }

    [Fact]
    public async Task A_clean_stop_hands_the_job_back_at_once()
    {
        using var stopping = new CancellationTokenSource();
        var runner = Runner(new FakeStep(Pipeline.Transcribe, async _ =>
        {
            await stopping.CancelAsync();
            stopping.Token.ThrowIfCancellationRequested();
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunOnceAsync("worker_a", stopping.Token));

        Assert.Equal(("pending", "transcribe", "transcribe: worker stopped"), await State());
    }

    [Fact]
    public async Task A_late_result_after_a_takeover_is_discarded()
    {
        // While worker_a is busy, its lease is taken by worker_b.
        var runner = Runner(new FakeStep(Pipeline.Transcribe, _ => _db.InTenantAsync("callpipeline", (c, tx) =>
            c.ExecuteAsync("UPDATE recordings SET locked_by = 'worker_b'", transaction: tx))));

        await runner.RunOnceAsync("worker_a", CancellationToken.None);

        Assert.Equal(("processing", "transcribe", null), await State());
    }

    [Fact]
    public async Task Reprocess_resumes_from_the_failed_step_without_repeating_earlier_ones()
    {
        var transcribe = new FakeStep(Pipeline.Transcribe);
        var mask = new FakeStep(Pipeline.Mask, call => call == 1 ? throw new PermanentStepException("bad input") : Task.CompletedTask);
        var runner = Runner(transcribe, mask);
        while (await runner.RunOnceAsync("worker_a", CancellationToken.None)) { }
        Assert.Equal(("failed", "mask", "mask: bad input"), await State());

        var queued = await new RecordingQueue(_pg.AppDataSource).ReprocessFailedAsync("callpipeline");
        while (await runner.RunOnceAsync("worker_a", CancellationToken.None)) { }

        Assert.Equal(["rec_001"], queued);
        Assert.Equal(("done", "done", null), await State());
        Assert.Equal(1, transcribe.Calls);
        Assert.Equal(2, mask.Calls);
    }

    private JobRunner Runner(params FakeStep[] overrides)
    {
        var handlers = Pipeline.Steps.Select(s => overrides.FirstOrDefault(o => o.Step == s) ?? new FakeStep(s));
        return new JobRunner(new RecordingQueue(_pg.AppDataSource), handlers, NoDelay, NullLogger<JobRunner>.Instance);
    }

    private Task<(string Status, string Step, string? LastError)> State() =>
        _db.InTenantAsync("callpipeline", (c, tx) => c.QuerySingleAsync<(string, string, string?)>(
            "SELECT status, step, last_error FROM recordings WHERE id = 'rec_001'", transaction: tx));

    private sealed class FakeStep(string step, Func<int, Task>? behaviour = null) : IStepHandler
    {
        public int Calls { get; private set; }
        public string Step => step;

        public async Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct)
        {
            Calls++;
            if (behaviour is not null)
                await behaviour(Calls);
            return (_, _) => Task.CompletedTask;
        }
    }
}
