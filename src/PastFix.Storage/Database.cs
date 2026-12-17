using System.Data;
using Dapper;
using Npgsql;
using Pgvector;
using Pgvector.Npgsql;

namespace PastFix.Storage;

/// <summary>Creates connections that understand pgvector's vector type, for Npgsql and Dapper.</summary>
public static class Database
{
    /// <summary>The setting that holds the connection string, under ConnectionStrings.</summary>
    public const string ConnectionStringName = "PastFix";

    /// <summary>
    /// The setting for the owner's connection string, under ConnectionStrings. Only migrations and loading use it (the
    /// load command, and the API when Database:LoadDataFolderOnStartup is set); the API serves as ConnectionStrings:PastFix.
    /// </summary>
    public const string OwnerConnectionStringName = "PastFixOwner";

    /// <summary>The command that (re)loads the database from the data folder.</summary>
    public const string LoadCommand = "dotnet run --project src/PastFix.Cli -- load";

    static Database() => SqlMapper.AddTypeHandler(new VectorHandler());

    /// <summary>
    /// The setting (a boolean) that says the connection string goes through a transaction pooler such as Neon's
    /// PgBouncer endpoint. It applies <see cref="ApplyPoolerSettings"/>; off, nothing changes.
    /// </summary>
    public const string PoolerSetting = "Database:Pooler";

    // Data sources made for a pooler, so migrations can refuse them whatever the host is called.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NpgsqlDataSource, object> Pooled = new();

    public static NpgsqlDataSource CreateDataSource(string connectionString, bool pooler = false)
    {
        var builder = new NpgsqlDataSourceBuilder(pooler ? ApplyPoolerSettings(connectionString) : connectionString);
        builder.UseVector();
        var dataSource = builder.Build();
        if (pooler)
        {
            Pooled.Add(dataSource, new object());
        }

        return dataSource;
    }

    /// <summary>
    /// The connection settings for a transaction pooler: no <c>DISCARD ALL</c> when a connection returns to Npgsql's pool
    /// (it means nothing there, and every setting we use is transaction-local), a small pool, and timeouts that leave
    /// room for a cold start.
    /// </summary>
    public static string ApplyPoolerSettings(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            NoResetOnClose = true, MaxPoolSize = 5, Timeout = 15, CommandTimeout = 30
        }.ConnectionString;

    /// <summary>
    /// Verified TLS (the server's certificate and host name) and SCRAM channel binding, as the demo's Neon strings need
    /// (plan 5.4). Both are the strictest values, so they are set whatever the string had.
    /// </summary>
    public static string RequireVerifiedTls(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString)
        {
            SslMode = SslMode.VerifyFull, ChannelBinding = ChannelBinding.Require
        }.ConnectionString;

    /// <summary>
    /// Refuses a data source that goes through a transaction pooler. Migrations hold a session advisory lock, and a
    /// pooler may give the unlock to another server connection; use the database's direct host.
    /// </summary>
    public static void RequireDirect(NpgsqlDataSource dataSource)
    {
        var host = new NpgsqlConnectionStringBuilder(dataSource.ConnectionString).Host ?? "";
        if (Pooled.TryGetValue(dataSource, out _) || host.Contains("-pooler", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Migrations and loading need a direct connection: they hold a session advisory lock, which a transaction pooler "
                + $"(PgBouncer, Neon's '-pooler' host) can't keep. Use the direct host (without '-pooler') in ConnectionStrings:{OwnerConnectionStringName}, "
                + $"and leave {PoolerSetting} off for it.");
        }
    }

    /// <summary>
    /// Begins a transaction in which row-level security shows only <paramref name="clientId"/>'s rows. The setting is
    /// local to the transaction, so a pooled connection (or PgBouncer in transaction mode) never carries it further.
    /// </summary>
    public static async Task<NpgsqlTransaction> BeginClientTransactionAsync(
        NpgsqlConnection connection, string clientId, CancellationToken cancellationToken = default)
    {
        var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await SetClientAsync(transaction, clientId, cancellationToken);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <summary>Switches an open transaction to <paramref name="clientId"/>, until the next switch or its end.</summary>
    public static Task SetClientAsync(NpgsqlTransaction transaction, string clientId, CancellationToken cancellationToken = default) =>
        transaction.Connection!.ExecuteAsync(new CommandDefinition(
            "select set_config('pastfix.client_id', @clientId, true)", new { clientId }, transaction,
            cancellationToken: cancellationToken));

    // What Pgvector.Dapper does, without its dependency on System.Data.SqlClient.
    private sealed class VectorHandler : SqlMapper.TypeHandler<Vector?>
    {
        public override void SetValue(IDbDataParameter parameter, Vector? value) => parameter.Value = value;

        public override Vector? Parse(object value) => (Vector)value;
    }
}
