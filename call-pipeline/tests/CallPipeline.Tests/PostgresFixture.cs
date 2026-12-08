using Npgsql;
using Testcontainers.PostgreSql;

namespace CallPipeline.Tests;

// One real Postgres 17 container for the whole test run, built from the same
// db/init scripts as docker compose, so tests check the real schema and policies.
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string AppPassword = "app_test_pw";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:17")
        .WithDatabase("callpipeline")
        .WithUsername("callpipeline_owner")
        .WithPassword("owner_test_pw")
        .WithEnvironment("CALLPIPELINE_APP_PASSWORD", AppPassword)
        .WithResourceMapping(new DirectoryInfo(FindInitScripts()), "/docker-entrypoint-initdb.d/")
        .Build();

    // Connects as callpipeline_app, exactly like the application does.
    public string AppConnectionString { get; private set; } = "";
    public NpgsqlDataSource AppDataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        AppConnectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Username = "callpipeline_app",
            Password = AppPassword,
        }.ConnectionString;
        AppDataSource = NpgsqlDataSource.Create(AppConnectionString);
    }

    public async Task DisposeAsync()
    {
        await AppDataSource.DisposeAsync();
        await _container.DisposeAsync();
    }

    private static string FindInitScripts()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CallPipeline.slnx")))
            dir = dir.Parent;
        return dir is null
            ? throw new InvalidOperationException("CallPipeline.slnx not found above the test output folder.")
            : Path.Combine(dir.FullName, "db", "init");
    }
}

[CollectionDefinition(nameof(PostgresCollection))]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
}
