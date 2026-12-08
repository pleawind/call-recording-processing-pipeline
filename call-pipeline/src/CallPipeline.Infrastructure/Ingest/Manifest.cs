using System.Text.Json;

namespace CallPipeline.Infrastructure.Ingest;

public sealed record Manifest(IReadOnlyList<ManifestTenant> Tenants, IReadOnlyList<ManifestRecording> Recordings)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static Manifest Load(string path) =>
        JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException($"{path} is empty.");
}

public sealed record ManifestTenant(string Id, string Name);

public sealed record ManifestRecording(
    string Id, string TenantId, string File, string Language, string Channel, DateTimeOffset RecordedAt);
