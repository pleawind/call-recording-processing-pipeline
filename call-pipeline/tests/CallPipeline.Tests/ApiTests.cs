using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using CallPipeline.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CallPipeline.Tests;

// Isolation as a caller sees it: tenant B's key never reaches tenant A's data.
public sealed class ApiTests : IAsyncLifetime
{
    private const string KeyA = "key-of-tenant-a", KeyB = "key-of-tenant-b";

    private readonly PostgresFixture _pg = new();
    private WebApplicationFactory<Program> _api = null!;

    public async Task InitializeAsync()
    {
        await _pg.InitializeAsync();
        var db = new Database(_pg.AppDataSource);
        foreach (var (tenant, key) in new[] { ("tenant_a", KeyA), ("tenant_b", KeyB) })
            await db.InTenantAsync(tenant, (c, tx) => c.ExecuteAsync(
                "INSERT INTO tenants (id, name, api_key_hash) VALUES (@tenant, @tenant, @hash)",
                new { tenant, hash = ApiKeys.Hash(key) }, tx));
        await db.InTenantAsync("tenant_a", async (c, tx) =>
        {
            await c.ExecuteAsync("""
                INSERT INTO recordings (tenant_id, id, file_path, language, recorded_at, status, step)
                VALUES ('tenant_a', 'rec_a', 'a.wav', 'tr', now(), 'done', 'done')
                """, transaction: tx);
            await c.ExecuteAsync("""
                INSERT INTO transcripts (tenant_id, recording_id, masked_text, stt_provider)
                VALUES ('tenant_a', 'rec_a', 'Merhaba [NAME].', 'test')
                """, transaction: tx);
        });
        _api = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.UseSetting("CALLPIPELINE_DB", _pg.AppConnectionString));
    }

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        await _pg.DisposeAsync();
    }

    [Fact]
    public async Task A_tenant_sees_its_own_recordings_and_transcripts()
    {
        var recordings = await Client(KeyA).GetFromJsonAsync<JsonElement[]>("/recordings");
        var transcript = await Client(KeyA).GetFromJsonAsync<JsonElement>("/recordings/rec_a/transcript");

        Assert.Equal("rec_a", Assert.Single(recordings!).GetProperty("id").GetString());
        Assert.Equal("Merhaba [NAME].", transcript.GetProperty("maskedText").GetString());
    }

    [Fact]
    public async Task Another_tenants_recording_is_not_found()
    {
        var response = await Client(KeyB).GetAsync("/recordings/rec_a/transcript");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty((await Client(KeyB).GetFromJsonAsync<JsonElement[]>("/recordings"))!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-key")]
    public async Task A_missing_or_unknown_key_is_rejected(string? key)
    {
        var response = await Client(key).GetAsync("/recordings");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private HttpClient Client(string? key)
    {
        var client = _api.CreateClient();
        if (key is not null)
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }
}
