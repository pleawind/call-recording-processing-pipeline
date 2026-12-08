using System.Text.Json;
using Dapper;
using CallPipeline.Core;
using CallPipeline.Core.Masking;
using CallPipeline.Infrastructure.Queue;

namespace CallPipeline.Infrastructure.Steps;

public sealed class MaskStep(Database db) : IStepHandler
{
    public string Step => Pipeline.Mask;

    public async Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct)
    {
        var rawText = await db.InTenantAsync(recording.TenantId, (c, tx) =>
            c.QuerySingleOrDefaultAsync<string?>(
                "SELECT raw_text FROM transcripts WHERE recording_id = @Id", new { recording.Id }, tx), ct)
            ?? throw new PermanentStepException("no raw transcript to mask");

        var result = PiiMasker.Mask(rawText);
        var counts = JsonSerializer.Serialize(result.Counts);

        // The raw text is dropped in the same transaction that stores the masked text.
        return (c, tx) => c.ExecuteAsync("""
            UPDATE transcripts
            SET masked_text = @Text, raw_text = NULL, pii_counts = @counts::jsonb, updated_at = now()
            WHERE recording_id = @Id
            """, new { result.Text, counts, recording.Id }, tx);
    }
}
