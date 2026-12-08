using Dapper;
using Npgsql;

namespace CallPipeline.Infrastructure;

// The only way to touch tenant data. Each call pins the tenant for exactly one
// transaction (set_config(..., true) = SET LOCAL), so the setting dies with the
// transaction and can never leak to the next user of a pooled connection.
public sealed class Database(NpgsqlDataSource dataSource)
{
    public async Task<T> InTenantAsync<T>(
        string tenantId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);

        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);

        await connection.ExecuteAsync(
            "SELECT set_config('app.tenant_id', @tenantId, true)",
            new { tenantId }, transaction);

        var result = await work(connection, transaction);
        await transaction.CommitAsync(ct);
        return result;
    }

    public Task InTenantAsync(
        string tenantId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task> work,
        CancellationToken ct = default) =>
        InTenantAsync(tenantId, async (c, tx) => { await work(c, tx); return true; }, ct);
}
