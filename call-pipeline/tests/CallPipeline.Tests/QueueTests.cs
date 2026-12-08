using Dapper;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Queue;

namespace CallPipeline.Tests;

// Own container per test: claiming looks at every tenant, so rows from other tests would interfere.
public sealed class QueueTests : IAsyncLifetime
{
    private readonly PostgresFixture _pg = new();
    private Database _db = null!;
    private RecordingQueue _queue = null!;

    public async Task InitializeAsync()
    {
        await _pg.InitializeAsync();
        _db = new Database(_pg.AppDataSource);
        _queue = new RecordingQueue(_pg.AppDataSource);
    }

    public Task DisposeAsync() => _pg.DisposeAsync();

    [Fact]
    public async Task Concurrent_claims_never_return_the_same_recording()
    {
        await Seed("callpipeline", Enumerable.Range(1, 20).Select(i => $"rec_{i:000}").ToArray());

        var claims = await Task.WhenAll(Enumerable.Range(1, 20)
            .Select(i => _queue.ClaimNextAsync($"worker_{i}", TimeSpan.FromMinutes(5))));

        Assert.All(claims, Assert.NotNull);
        Assert.Equal(20, claims.Select(c => c!.Id).Distinct().Count());
        Assert.Null(await _queue.ClaimNextAsync("worker_late", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task A_recording_whose_lease_expired_is_claimed_again()
    {
        await Seed("callpipeline", "rec_001");
        var first = await _queue.ClaimNextAsync("worker_killed", TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);

        var second = await _queue.ClaimNextAsync("worker_b", TimeSpan.FromMinutes(5));

        Assert.Equal(first!.Id, second!.Id);
        var attempts = await _db.InTenantAsync("callpipeline", (c, tx) =>
            c.QuerySingleAsync<int>("SELECT attempts FROM recordings WHERE id = 'rec_001'", transaction: tx));
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Done_failed_and_not_yet_due_recordings_are_not_claimed()
    {
        await Seed("callpipeline", "rec_done", "rec_failed", "rec_later");
        await _db.InTenantAsync("callpipeline", (c, tx) => c.ExecuteAsync("""
            UPDATE recordings SET status = 'done' WHERE id = 'rec_done';
            UPDATE recordings SET status = 'failed' WHERE id = 'rec_failed';
            UPDATE recordings SET next_attempt_at = now() + interval '1 hour' WHERE id = 'rec_later';
            """, transaction: tx));

        Assert.Null(await _queue.ClaimNextAsync("worker_a", TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Claims_cross_tenants_but_returns_the_owning_tenant()
    {
        await Seed("acme", "rec_001");

        var claim = await _queue.ClaimNextAsync("worker_a", TimeSpan.FromMinutes(5));

        Assert.Equal(new ClaimedRecording("acme", "rec_001", "transcribe", 1), claim);
    }

    private Task Seed(string tenant, params string[] ids) => _db.InTenantAsync(tenant, async (c, tx) =>
    {
        await c.ExecuteAsync("INSERT INTO tenants (id, name) VALUES (@tenant, @tenant) ON CONFLICT DO NOTHING",
            new { tenant }, tx);
        foreach (var id in ids)
            await c.ExecuteAsync("""
                INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at)
                VALUES (@tenant, @id, 'x.wav', 'tr', now())
                """, new { tenant, id }, tx);
    });
}
