using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Ingest;
using CallPipeline.Infrastructure.Queue;

using Dapper;

return args switch
{
    ["ingest"] => await Ingest("manifest.json"),
    ["ingest", var manifestPath] => await Ingest(manifestPath),
    ["reprocess", var tenantId] => await Reprocess(tenantId, null),
    ["reprocess", var tenantId, var recordingId] => await Reprocess(tenantId, recordingId),
    ["status", var tenantId] => await Status(tenantId),
    ["api-key", var tenantId] => await IssueApiKey(tenantId),
    _ => Usage(),
};

static async Task<int> Ingest(string manifestPath)
{
    await using var dataSource = CallPipelineDataSource.FromEnvironment();
    var result = await new ManifestIngestor(new Database(dataSource)).IngestAsync(manifestPath);

    Console.WriteLine($"{result.Total} recordings in manifest, {result.Added} newly stored, " +
                      $"{result.Total - result.Added} already known.");
    foreach (var id in result.MissingFiles)
        Console.Error.WriteLine($"MISSING AUDIO: {id} stored as failed; add the file and run reprocess.");
    foreach (var (id, original) in result.Duplicates)
        Console.WriteLine($"DUPLICATE AUDIO: {id} is the same file as {original}; stored as done, not processed.");
    return result.MissingFiles.Count == 0 ? 0 : 1;
}

static async Task<int> Reprocess(string tenantId, string? recordingId)
{
    await using var dataSource = CallPipelineDataSource.FromEnvironment();
    var ids = await new RecordingQueue(dataSource).ReprocessFailedAsync(tenantId, recordingId);

    Console.WriteLine(ids.Count == 0
        ? "No failed recordings to reprocess."
        : $"Queued again from their failed step: {string.Join(", ", ids.Order())}");
    return 0;
}

static async Task<int> Status(string tenantId)
{
    await using var dataSource = CallPipelineDataSource.FromEnvironment();
    var rows = (await new Database(dataSource).InTenantAsync(tenantId, (c, tx) =>
        c.QueryAsync<(string Id, string Status, string Step, int Attempts, string? Note)>("""
            SELECT id, status, step, attempts, coalesce('duplicate of ' || duplicate_of, last_error)
            FROM recordings ORDER BY id
            """, transaction: tx))).ToList();

    foreach (var r in rows)
        Console.WriteLine($"{r.Id,-10} {r.Status,-10} {r.Step,-10} {r.Attempts,2}  {r.Note?[..Math.Min(r.Note.Length, 90)]}");
    Console.WriteLine(string.Join(", ", rows.GroupBy(r => r.Status).Select(g => $"{g.Key}: {g.Count()}")));
    return 0;
}

// Prints a new key once and stores only its hash; an earlier key stops working.
static async Task<int> IssueApiKey(string tenantId)
{
    await using var dataSource = CallPipelineDataSource.FromEnvironment();
    var key = ApiKeys.Generate();
    var updated = await new Database(dataSource).InTenantAsync(tenantId, (c, tx) =>
        c.ExecuteAsync("UPDATE tenants SET api_key_hash = @hash", new { hash = ApiKeys.Hash(key) }, tx));
    if (updated == 0)
    {
        Console.Error.WriteLine($"Unknown tenant: {tenantId}");
        return 1;
    }
    Console.WriteLine(key);
    return 0;
}

static int Usage()
{
    Console.Error.WriteLine("usage: callpipeline ingest [manifest.json] | reprocess <tenant> [recording_id] | status <tenant> | api-key <tenant>");
    return 2;
}