using Npgsql;
using PastFix.Storage;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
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

    /// <summary>
    /// The pooler's image, pinned by digest (edoburu/pgbouncer, PgBouncer 1.26.1, pulled 2026-12-17). The tests run it in
    /// transaction mode, as Neon's pooled endpoint does.
    /// </summary>
    public const string PgBouncerImage = "edoburu/pgbouncer@sha256:bc8b7853f9f0b488bd2c5c68d9c83f0466f6e874b7a8e027298e9cffb4f44e3a";

    internal const string PostgresAlias = "postgres";

    internal static async Task<INetwork> NetworkAsync() => await Network.Value;

    // The Postgres container and the pooler share this network, so the pooler can reach it by name.
    private static readonly Lazy<Task<INetwork>> Network = new(async () =>
    {
        var network = new NetworkBuilder().Build();
        await network.CreateAsync();
        return network;
    });

    // Started on first use. Testcontainers removes it when the test run ends. Roles are cluster-wide, so the app
    // login is created once here; each migrated database then grants it pastfix_app.
    private static readonly Lazy<Task<PostgreSqlContainer>> Container = new(async () =>
    {
        var network = await Network.Value;
        var container = new PostgreSqlBuilder(Image).WithNetwork(network).WithNetworkAliases(PostgresAlias).Build();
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

/// <summary>A PgBouncer in <c>pool_mode=transaction</c> in front of the test Postgres, for the tests that need a pooler's view.</summary>
public sealed class PgBouncer : IAsyncDisposable
{
    private const ushort Port = 5432;

    private const UnixFileModes ReadOnlyMode = UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead;

    private readonly IContainer _container;
    private readonly DatabaseLogins _direct;

    private PgBouncer(IContainer container, DatabaseLogins direct)
    {
        _container = container;
        _direct = direct;
    }

    /// <summary>The same two logins, through the pooler.</summary>
    public DatabaseLogins Logins => new(Through(_direct.Owner), Through(_direct.App));

    /// <summary>Starts a pooler with two server connections per database and user, so transactions really are shared.</summary>
    public static async Task<PgBouncer> StartAsync(DatabaseLogins direct)
    {
        var network = await PostgresDatabase.NetworkAsync();
        var users = new[] { direct.Owner, direct.App }.Select(c => new NpgsqlConnectionStringBuilder(c)).ToList();
        var userlist = string.Join('\n', users.Select(u => $"\"{u.Username}\" \"{u.Password}\""));
        var config = string.Join('\n',
            "[databases]",
            $"* = host={PostgresDatabase.PostgresAlias} port=5432",
            "[pgbouncer]",
            "listen_addr = 0.0.0.0",
            $"listen_port = {Port}",
            "unix_socket_dir =",
            "auth_type = plain",
            "auth_file = /etc/pgbouncer/userlist.txt",
            "pool_mode = transaction",
            "default_pool_size = 2",
            "max_client_conn = 100",
            "ignore_startup_parameters = extra_float_digits",
            "");
        var container = new ContainerBuilder(PostgresDatabase.PgBouncerImage)
            .WithNetwork(network)
            .WithPortBinding(Port, true)
            .WithResourceMapping(System.Text.Encoding.UTF8.GetBytes(config), FilePath.Of("/etc/pgbouncer/pgbouncer.ini"), 0, 0, ReadOnlyMode)
            .WithResourceMapping(System.Text.Encoding.UTF8.GetBytes(userlist + "\n"), FilePath.Of("/etc/pgbouncer/userlist.txt"), 0, 0, ReadOnlyMode)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(Port))
            .Build();
        await container.StartAsync();
        return new PgBouncer(container, direct);
    }

    private string Through(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString)
    {
        Host = _container.Hostname, Port = _container.GetMappedPublicPort(Port)
    }.ConnectionString;

    public ValueTask DisposeAsync() => _container.DisposeAsync();
}
