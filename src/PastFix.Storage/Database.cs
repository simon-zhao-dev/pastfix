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

    public static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UseVector();
        return builder.Build();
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
