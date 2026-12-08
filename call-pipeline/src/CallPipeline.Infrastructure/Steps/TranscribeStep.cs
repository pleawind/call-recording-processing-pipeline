using System.Security.Cryptography;
using Dapper;
using CallPipeline.Core;
using CallPipeline.Infrastructure.Queue;
using CallPipeline.Infrastructure.Stt;

namespace CallPipeline.Infrastructure.Steps;

public sealed class TranscribeStep(Database db, ISpeechToText stt, string audioRoot) : IStepHandler
{
    public string Step => Pipeline.Transcribe;

    public async Task<SaveResult> RunAsync(ClaimedRecording recording, CancellationToken ct)
    {
        var (filePath, language) = await db.InTenantAsync(recording.TenantId, (c, tx) =>
            c.QuerySingleAsync<(string, string)>(
                "SELECT file_path, language FROM recordings WHERE id = @Id", new { recording.Id }, tx), ct);

        var fullPath = Path.Combine(audioRoot, filePath);
        if (!File.Exists(fullPath))
            throw new PermanentStepException($"audio file not found: {filePath}");

        await using var audio = File.OpenRead(fullPath);
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(audio, ct));
        audio.Position = 0;
        var text = await stt.TranscribeAsync(audio, Path.GetFileName(filePath), language, ct);

        // An empty text (a call with no speech) is a valid result, not an error.
        return async (c, tx) =>
        {
            await c.ExecuteAsync("""
                INSERT INTO transcripts (tenant_id, recording_id, raw_text, stt_provider)
                VALUES (@TenantId, @Id, @text, @provider)
                ON CONFLICT (tenant_id, recording_id)
                DO UPDATE SET raw_text = EXCLUDED.raw_text, masked_text = NULL,
                              stt_provider = EXCLUDED.stt_provider, updated_at = now()
                """, new { recording.TenantId, recording.Id, text, provider = stt.Provider }, tx);
            await c.ExecuteAsync(
                "UPDATE recordings SET audio_sha256 = @sha256 WHERE id = @Id", new { sha256, recording.Id }, tx);
        };
    }
}
