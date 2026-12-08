using Npgsql;

namespace CallPipeline.Infrastructure;

public static class CallPipelineDataSource
{
    // Always the callpipeline_app role (never the owner), so RLS applies to every process.
    public static NpgsqlDataSource FromEnvironment() =>
        NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("CALLPIPELINE_DB")
            ?? throw new InvalidOperationException("Set CALLPIPELINE_DB to the callpipeline_app connection string."));
}
