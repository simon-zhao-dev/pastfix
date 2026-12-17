using Npgsql;
using PastFix.Storage;
using Testcontainers.PostgreSql;

namespace PastFix.TestSupport;

/// <summary>The two connection strings of one test database: the owner (migrates, loads) and the API's app login.</summary>
public sealed record DatabaseLogins(string Owner, string App);

/// <summary>
/// Real Postgres for tests: one container per test run, and a fresh, migrated database for each caller, so tests
/// can't see each other's rows or your local pastfix database. Needs Docker.
/// </summary>
public static class PostgresDatabase
{
    /// <summary>The same image as docker-compose.yml; a test checks that they agree.</summary>
    public const string Image = "pgvector/pgvector:0.8.2-pg17";

    /// <summary>The API's login: a member of pastfix_app, so row-level security applies to it.</summary>
    public const string AppLogin = "pastfix_api";

    // A throwaway container's password, not a secret.
    private const string AppPassword = "pastfix_api_test";

    // Started on first use. Testcontainers removes it when the test run ends. Roles are cluster-wide, so the app
    // login is created once here; each migrated database then grants it pastfix_app.
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(async () =>
    {
        var container = new PostgreSqlBuilder(Image).Build();
        await container.StartAsync();
        await using var admin = new NpgsqlConnection(container.GetConnectionString());
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"create role {AppLogin} login password '{AppPassword}'", admin);
        await create.ExecuteNonQueryAsync();
        return container;
    });

    // Concurrent grants of the same cluster-wide membership can collide, so test classes take turns.
    private static readonly SemaphoreSlim GrantLock = new(1, 1);

    /// <summary>A new, empty database with the schema applied, as the owner.</summary>
    public static async Task<NpgsqlDataSource> CreateAsync() =>
        Database.CreateDataSource((await CreateLoginsAsync()).Owner);

    /// <summary>
    /// The owner's connection string of a new database, for code that opens its own connections, such as the API.
    /// Without <paramref name="migrate"/>, the database has no tables at all.
    /// </summary>
    public static async Task<string> CreateConnectionStringAsync(bool migrate = true) =>
        (await CreateLoginsAsync(migrate)).Owner;

    /// <summary>
    /// A new database and both of its logins. With <paramref name="migrate"/>, the schema is applied and the app login
    /// is granted pastfix_app (without it, the role doesn't exist yet, so the app login can read nothing).
    /// </summary>
    public static async Task<DatabaseLogins> CreateLoginsAsync(bool migrate = true)
    {
        var container = await Container.Value;
        var name = $"test_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(container.GetConnectionString()))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"create database {name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        var owner = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString;
        var app = new NpgsqlConnectionStringBuilder(container.GetConnectionString())
        {
            Database = name, Username = AppLogin, Password = AppPassword
        }.ConnectionString;
        if (migrate)
        {
            await using var dataSource = Database.CreateDataSource(owner);
            await SchemaMigrator.MigrateAsync(dataSource);
            await GrantLock.WaitAsync();
            try
            {
                await DataLoader.EnsureAppLoginAsync(dataSource, AppLogin);
            }
            finally
            {
                GrantLock.Release();
            }
        }

        return new DatabaseLogins(owner, app);
    }
}
