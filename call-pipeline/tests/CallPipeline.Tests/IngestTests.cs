using System.Text.Json;
using Dapper;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Ingest;

namespace CallPipeline.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class IngestTests(PostgresFixture fixture) : IDisposable
{
    private readonly Database _db = new(fixture.AppDataSource);
    private readonly string _dir = Directory.CreateTempSubdirectory("callpipeline-ingest-").FullName;
    private readonly string _tenant = "t_" + Guid.NewGuid().ToString("N")[..8];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Queues_every_recording_as_pending_at_the_first_step()
    {
        var result = await new ManifestIngestor(_db).IngestAsync(WriteManifest(["rec_a", "rec_b"], []));

        Assert.Equal(2, result.Added);
        var rows = (await _db.InTenantAsync(_tenant, (c, tx) =>
            c.QueryAsync<(string Id, string Status, string Step, DateTime RecordedAt)>(
                "SELECT id, status, step, recorded_at FROM recordings ORDER BY id", transaction: tx))).ToList();
        Assert.Equal(["rec_a", "rec_b"], rows.Select(r => r.Id));
        Assert.All(rows, r => Assert.Equal(("pending", "transcribe"), (r.Status, r.Step)));
        Assert.Equal(new DateTime(2026, 10, 30, 5, 49, 28, DateTimeKind.Utc), rows[0].RecordedAt);
    }

    [Fact]
    public async Task Running_ingest_again_neither_duplicates_nor_resets_progress()
    {
        var manifest = WriteManifest(["rec_a"], []);
        await new ManifestIngestor(_db).IngestAsync(manifest);
        await _db.InTenantAsync(_tenant, (c, tx) =>
            c.ExecuteAsync("UPDATE recordings SET status = 'done', step = 'done'", transaction: tx));

        var second = await new ManifestIngestor(_db).IngestAsync(manifest);

        Assert.Equal(0, second.Added);
        var status = await _db.InTenantAsync(_tenant, (c, tx) =>
            c.QuerySingleAsync<string>("SELECT status FROM recordings", transaction: tx));
        Assert.Equal("done", status);
    }

    [Fact]
    public async Task Missing_audio_is_stored_as_failed_with_the_reason()
    {
        var result = await new ManifestIngestor(_db).IngestAsync(WriteManifest(["rec_a"], ["rec_gone"]));

        Assert.Equal(2, result.Added);
        Assert.Equal(["rec_gone"], result.MissingFiles);
        var gone = await _db.InTenantAsync(_tenant, (c, tx) =>
            c.QuerySingleAsync<(string Status, string Step, string LastError)>(
                "SELECT status, step, last_error FROM recordings WHERE id = 'rec_gone'", transaction: tx));
        Assert.Equal(("failed", "transcribe"), (gone.Status, gone.Step));
        Assert.Contains("rec_gone.wav", gone.LastError);
    }

    [Fact]
    public async Task The_same_audio_under_a_second_id_is_stored_as_a_duplicate_and_not_processed()
    {
        var manifest = WriteManifest(["rec_a", "rec_b"], []);
        File.Copy(Path.Combine(_dir, "rec_a.wav"), Path.Combine(_dir, "rec_b.wav"), overwrite: true);

        var result = await new ManifestIngestor(_db).IngestAsync(manifest);

        Assert.Equal("rec_a", result.Duplicates["rec_b"]);
        var rows = (await _db.InTenantAsync(_tenant, (c, tx) =>
            c.QueryAsync<(string Id, string Status, string Step, string? DuplicateOf)>(
                "SELECT id, status, step, duplicate_of FROM recordings ORDER BY id", transaction: tx))).ToList();
        Assert.Equal(("rec_a", "pending", "transcribe", null), rows[0]);
        Assert.Equal(("rec_b", "done", "done", "rec_a"), rows[1]);
    }

    private string WriteManifest(string[] withAudio, string[] withoutAudio)
    {
        foreach (var id in withAudio)
            File.WriteAllText(Path.Combine(_dir, $"{id}.wav"), $"audio of {id}");

        var manifest = new
        {
            tenants = new[] { new { id = _tenant, name = "Test" } },
            recordings = withAudio.Concat(withoutAudio).Select(id => new
            {
                id,
                tenant_id = _tenant,
                file = $"{id}.wav",
                language = "tr",
                channel = "phone",
                recorded_at = "2026-10-30T08:49:28+03:00",
            }),
        };
        var path = Path.Combine(_dir, "manifest.json");
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
        return path;
    }
}
