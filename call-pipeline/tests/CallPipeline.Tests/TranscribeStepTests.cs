using Dapper;
using CallPipeline.Core;
using CallPipeline.Infrastructure;
using CallPipeline.Infrastructure.Queue;
using CallPipeline.Infrastructure.Steps;
using CallPipeline.Infrastructure.Stt;

namespace CallPipeline.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class TranscribeStepTests(PostgresFixture fixture) : IDisposable
{
    private readonly Database _db = new(fixture.AppDataSource);
    private readonly string _dir = Directory.CreateTempSubdirectory("callpipeline-audio-").FullName;
    private readonly string _tenant = "t_" + Guid.NewGuid().ToString("N")[..8];

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Stores_the_raw_transcript_and_the_audio_hash()
    {
        File.WriteAllText(Path.Combine(_dir, "rec_a.wav"), "fake audio");
        await Seed("rec_a");
        var step = new TranscribeStep(_db, new FakeStt("Merhaba, toplantı istiyorum."), _dir);

        var save = await step.RunAsync(Job("rec_a"), CancellationToken.None);
        await _db.InTenantAsync(_tenant, (c, tx) => save(c, tx));

        var row = await _db.InTenantAsync(_tenant, (c, tx) => c.QuerySingleAsync<(string RawText, string Provider, string Sha)>("""
            SELECT t.raw_text, t.stt_provider, r.audio_sha256
            FROM transcripts t JOIN recordings r ON r.tenant_id = t.tenant_id AND r.id = t.recording_id
            """, transaction: tx));
        Assert.Equal(("Merhaba, toplantı istiyorum.", "fake"), (row.RawText, row.Provider));
        Assert.Equal(64, row.Sha.Length);
    }

    [Fact]
    public async Task A_missing_audio_file_is_a_permanent_error()
    {
        await Seed("rec_gone");
        var step = new TranscribeStep(_db, new FakeStt("unused"), _dir);

        await Assert.ThrowsAsync<PermanentStepException>(() => step.RunAsync(Job("rec_gone"), CancellationToken.None));
    }

    private ClaimedRecording Job(string id) => new(_tenant, id, Pipeline.Transcribe, 1);

    private Task Seed(string id) => _db.InTenantAsync(_tenant, async (c, tx) =>
    {
        await c.ExecuteAsync("INSERT INTO tenants (id, name) VALUES (@_tenant, 'Test') ON CONFLICT DO NOTHING",
            new { _tenant }, tx);
        await c.ExecuteAsync("""
            INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at)
            VALUES (@_tenant, @id, @file, 'tr', now())
            """, new { _tenant, id, file = $"{id}.wav" }, tx);
    });

    private sealed class FakeStt(string text) : ISpeechToText
    {
        public string Provider => "fake";

        public Task<string> TranscribeAsync(Stream audio, string fileName, string language, CancellationToken ct) =>
            Task.FromResult(text);
    }
}
