using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace CallPipeline.Infrastructure;

public static class ApiKeys
{
    public static string Generate() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    // Keys are 256 random bits, so a plain SHA-256 is enough. A slow hash protects guessable passwords.
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static async Task<string?> FindTenantAsync(NpgsqlDataSource dataSource, string key, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT tenant_for_api_key(@hash)", new { hash = Hash(key) }, cancellationToken: ct));
    }
}
