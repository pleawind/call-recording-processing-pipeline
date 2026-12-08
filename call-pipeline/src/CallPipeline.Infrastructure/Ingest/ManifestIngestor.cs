using System.Security.Cryptography;
using Dapper;

namespace CallPipeline.Infrastructure.Ingest;

public sealed record IngestResult(
    int Total, int Added, IReadOnlyList<string> MissingFiles, IReadOnlyDictionary<string, string> Duplicates);

// Queues every recording in the manifest as pending. Safe to run any number of
// times: existing recordings are left untouched, whatever step they are in.
public sealed class ManifestIngestor(Database db)
{
    public async Task<IngestResult> IngestAsync(string manifestPath, CancellationToken ct = default)
    {
        var manifest = Manifest.Load(manifestPath);
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;

        var unknown = manifest.Recordings.Where(r => manifest.Tenants.All(t => t.Id != r.TenantId)).ToList();
        if (unknown.Count > 0)
            throw new InvalidDataException(
                $"Recordings with a tenant not in the manifest: {string.Join(", ", unknown.Select(r => r.Id))}");

        var added = 0;
        var missing = new List<string>();
        var duplicates = new Dictionary<string, string>();

        foreach (var tenant in manifest.Tenants)
        {
            var recordings = manifest.Recordings.Where(r => r.TenantId == tenant.Id).ToList();

            added += await db.InTenantAsync(tenant.Id, async (c, tx) =>
            {
                await c.ExecuteAsync(
                    "INSERT INTO tenants (id, name) VALUES (@Id, @Name) ON CONFLICT (id) DO NOTHING",
                    tenant, tx);

                var inserted = 0;
                    foreach (var r in recordings)
                {
                    var audioPath = Path.Combine(baseDir, r.File);
                    var sha256 = File.Exists(audioPath) ? await Sha256Async(audioPath, ct) : null;
                    if (sha256 is null)
                        missing.Add(r.Id);

                    // The same audio under a second id is the same call: stored and visible, but not
                    // transcribed or sent to the CRM twice. RLS limits the search to this tenant.
                    var duplicateOf = sha256 is null ? null : await c.QueryFirstOrDefaultAsync<string?>("""
                        SELECT id FROM recordings
                        WHERE audio_sha256 = @sha256 AND id <> @Id AND duplicate_of IS NULL
                        ORDER BY id LIMIT 1
                        """, new { sha256, r.Id }, tx);
                    if (duplicateOf is not null)
                        duplicates[r.Id] = duplicateOf;

                    // A missing file is still recorded, as failed with the reason, so the recording
                    // is visible and can be reprocessed once the file is in place.
                    inserted += await c.ExecuteAsync("""
                        INSERT INTO recordings (tenant_id, id, file_path, audio_sha256, duplicate_of, language,
                                                recorded_at, status, step, last_error)
                        VALUES (@TenantId, @Id, @File, @sha256, @duplicateOf, @Language,
                                @RecordedAt, @Status, @Step, @LastError)
                        ON CONFLICT (tenant_id, id) DO NOTHING
                        """,
                        new
                        {
                            r.TenantId, r.Id, r.File, r.Language, sha256, duplicateOf,
                            RecordedAt = r.RecordedAt.ToUniversalTime(),
                            Status = (sha256, duplicateOf) switch { (null, _) => "failed", (_, null) => "pending", _ => "done" },
                            Step = duplicateOf is null ? "transcribe" : "done",
                            LastError = sha256 is null ? $"audio file not found: {r.File}" : null,
                        }, tx);
                }

                return inserted;
            }, ct);
        }

        return new IngestResult(manifest.Recordings.Count, added, missing, duplicates);
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}
