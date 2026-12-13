using Npgsql;
using PastFix.Storage;
using Testcontainers.PostgreSql;

namespace PastFix.TestSupport;

/// <summary>
/// Real Postgres for tests: one container per test run, and a fresh, migrated database for each caller, so tests
/// can't see each other's rows or your local pastfix database. Needs Docker.
/// </summary>
public static class PostgresDatabase
{
    /// <summary>The same image as docker-compose.yml; a test checks that they agree.</summary>
    public const string Image = "pgvector/pgvector:0.8.2-pg17";

    // Started on first use. Testcontainers removes it when the test run ends.
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(async () =>
    {
        var container = new PostgreSqlBuilder(Image).Build();
        await container.StartAsync();
        return container;
    });

    /// <summary>A new, empty database with the schema applied.</summary>
    public static async Task<NpgsqlDataSource> CreateAsync()
    {
        var dataSource = Database.CreateDataSource(await CreateConnectionStringAsync(migrate: false));
        await SchemaMigrator.MigrateAsync(dataSource);
        return dataSource;
    }

    /// <summary>
    /// The connection string of a new database, for code that opens its own connections, such as the API. Without
    /// <paramref name="migrate"/>, the database has no tables at all.
    /// </summary>
    public static async Task<string> CreateConnectionStringAsync(bool migrate = true)
    {
        var container = await Container.Value;
        var name = $"test_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(container.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"create database {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var connectionString = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString;
        if (migrate)
        {
            await using var dataSource = Database.CreateDataSource(connectionString);
            await SchemaMigrator.MigrateAsync(dataSource);
        }

        return connectionString;
    }
}
