using Dapper;
using CallPipeline.Core;
using CallPipeline.Infrastructure.Extraction;
using CallPipeline.Infrastructure.Queue;

namespace CallPipeline.Infrastructure.Steps;

public sealed class ExtractStep(Database db, ICallAnalyzer analyzer) : IStepHandler
{
    public string Step => Pipeline.Extract;

    public async Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct)
    {
        var call = await db.InTenantAsync(recording.TenantId, (c, tx) =>
            c.QuerySingleOrDefaultAsync<CallRow>("""
                SELECT t.masked_text AS MaskedText, r.recorded_at AS RecordedAt
                FROM recordings r
                JOIN transcripts t ON t.tenant_id = r.tenant_id AND t.recording_id = r.id
                WHERE r.id = @Id
                """, new { recording.Id }, tx), ct);
        if (call?.MaskedText is null)
            throw new PermanentStepException("no masked transcript to read");

        var facts = await analyzer.AnalyzeAsync(call.MaskedText, new DateTimeOffset(call.RecordedAt), ct);

        // A second extraction (reprocess) never overwrites a row that already reached the CRM.
        // Npgsql only writes UTC values to timestamptz, hence ToUniversalTime.
        return async (c, tx) =>
        {
            if (facts.Meeting is { } m)
                await c.ExecuteAsync("""
                    INSERT INTO meetings (tenant_id, recording_id, requested_text, requested_start, requested_end)
                    VALUES (@TenantId, @Id, @Text, @Start, @End)
                    ON CONFLICT (tenant_id, recording_id) DO UPDATE
                    SET requested_text = EXCLUDED.requested_text, requested_start = EXCLUDED.requested_start,
                        requested_end = EXCLUDED.requested_end, updated_at = now()
                    WHERE meetings.status = 'pending'
                    """, new
                    {
                        recording.TenantId, recording.Id, m.Text,
                        Start = m.Start?.ToUniversalTime(), End = m.End?.ToUniversalTime(),
                    }, tx);

            if (facts.ComplaintSummary is { } summary)
                await c.ExecuteAsync("""
                    INSERT INTO complaints (tenant_id, recording_id, summary)
                    VALUES (@TenantId, @Id, @summary)
                    ON CONFLICT (tenant_id, recording_id) DO UPDATE
                    SET summary = EXCLUDED.summary, updated_at = now()
                    WHERE complaints.status = 'pending'
                    """, new { recording.TenantId, recording.Id, summary }, tx);
        };
    }

    // Npgsql reads timestamptz as a UTC DateTime.
    private sealed record CallRow(string? MaskedText, DateTime RecordedAt);
}
