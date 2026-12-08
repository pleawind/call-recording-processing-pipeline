using Dapper;
using CallPipeline.Infrastructure;
using Npgsql;

namespace CallPipeline.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class TenantIsolationTests(PostgresFixture fixture) : IAsyncLifetime
{
    private readonly Database _db = new(fixture.AppDataSource);

    // Fresh tenant ids per test, so tests sharing the container never see each other's rows.
    private readonly string _callpipeline = "callpipeline_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _acme = "acme_" + Guid.NewGuid().ToString("N")[..8];

    public Task InitializeAsync() => Task.WhenAll(Seed(_callpipeline), Seed(_acme));

    public Task DisposeAsync() => Task.CompletedTask;

    // Both tenants get a recording with the same id, the case most likely to mix up.
    private Task Seed(string tenant) => _db.InTenantAsync(tenant, async (c, tx) =>
    {
        await c.ExecuteAsync("INSERT INTO tenants (id, name) VALUES (@tenant, @tenant)", new { tenant }, tx);
        await c.ExecuteAsync("""
            INSERT INTO recordings (tenant_id, id, file_path, audio_sha256, language, recorded_at)
            VALUES (@tenant, 'rec_001', 'x.wav', 'sha', 'tr', now())
            """, new { tenant }, tx);
        await c.ExecuteAsync("""
            INSERT INTO transcripts (tenant_id, recording_id, masked_text, stt_provider)
            VALUES (@tenant, 'rec_001', @text, 'test')
            """, new { tenant, text = $"secret of {tenant}" }, tx);
    });

    [Fact]
    public async Task Tenant_sees_only_its_own_recordings()
    {
        var owners = await _db.InTenantAsync(_callpipeline, (c, tx) =>
            c.QueryAsync<string>("SELECT tenant_id FROM recordings", transaction: tx));

        Assert.Equal([_callpipeline], owners.Distinct());
    }

    [Fact]
    public async Task Asking_for_another_tenant_explicitly_returns_nothing()
    {
        var texts = await _db.InTenantAsync(_callpipeline, (c, tx) =>
            c.QueryAsync<string>("SELECT masked_text FROM transcripts WHERE tenant_id = @other",
                new { other = _acme }, tx));

        Assert.Empty(texts);
    }

    [Fact]
    public async Task Cannot_insert_rows_for_another_tenant()
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => _db.InTenantAsync(_callpipeline, (c, tx) =>
            c.ExecuteAsync("""
                INSERT INTO recordings (tenant_id, id, file_path, audio_sha256, language, recorded_at)
                VALUES (@other, 'rec_999', 'x.wav', 'sha', 'tr', now())
                """, new { other = _acme }, tx)));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    [Fact]
    public async Task Cannot_update_another_tenants_rows()
    {
        var updated = await _db.InTenantAsync(_callpipeline, (c, tx) =>
            c.ExecuteAsync("UPDATE recordings SET status = 'failed' WHERE tenant_id = @other",
                new { other = _acme }, tx));

        Assert.Equal(0, updated);

        var status = await _db.InTenantAsync(_acme, (c, tx) =>
            c.QuerySingleAsync<string>("SELECT status FROM recordings WHERE id = 'rec_001'", transaction: tx));
        Assert.Equal("pending", status);
    }

    [Fact]
    public async Task Without_a_tenant_nothing_is_visible()
    {
        await using var c = await fixture.AppDataSource.OpenConnectionAsync();

        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM recordings"));
    }

    [Fact]
    public async Task Tenant_setting_does_not_leak_to_the_next_user_of_a_pooled_connection()
    {
        // One physical connection that is not reset on return (like PgBouncer in
        // transaction mode). A session-level SET would leak here; SET LOCAL must not.
        var builder = new NpgsqlConnectionStringBuilder(fixture.AppConnectionString)
        {
            MaxPoolSize = 1,
            NoResetOnClose = true,
        };
        await using var pool = NpgsqlDataSource.Create(builder.ConnectionString);
        await new Database(pool).InTenantAsync(_callpipeline, (c, tx) => c.ExecuteAsync("SELECT 1", transaction: tx));

        await using var c = await pool.OpenConnectionAsync();
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT count(*) FROM recordings"));
    }

    [Fact]
    public async Task App_role_cannot_delete()
    {
        var ex = await Assert.ThrowsAsync<PostgresException>(() => _db.InTenantAsync(_callpipeline, (c, tx) =>
            c.ExecuteAsync("DELETE FROM recordings", transaction: tx)));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
    }

    [Fact]
    public async Task App_role_cannot_bypass_row_level_security()
    {
        await using var c = await fixture.AppDataSource.OpenConnectionAsync();

        var bypasses = await c.ExecuteScalarAsync<bool>(
            "SELECT rolsuper OR rolbypassrls FROM pg_roles WHERE rolname = current_user");

        Assert.False(bypasses);
    }

    // Guards the future: a new table added without RLS fails this test.
    [Fact]
    public async Task Every_table_has_row_level_security_forced()
    {
        await using var c = await fixture.AppDataSource.OpenConnectionAsync();

        var unprotected = await c.QueryAsync<string>("""
            SELECT c.relname FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind = 'r'
              AND NOT (c.relrowsecurity AND c.relforcerowsecurity)
            """);

        Assert.Empty(unprotected);
    }
}
