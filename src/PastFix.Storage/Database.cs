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

    /// <summary>The command that (re)loads the database from the data folder.</summary>
    public const string LoadCommand = "dotnet run --project src/PastFix.Cli -- load";

    static Database() => SqlMapper.AddTypeHandler(new VectorHandler());

    public static NpgsqlDataSource CreateDataSource(string connectionString)
    {
        var builder = new NpgsqlDataSourceBuilder(connectionString);
        builder.UseVector();
        return builder.Build();
    }

    // What Pgvector.Dapper does, without its dependency on System.Data.SqlClient.
    private sealed class VectorHandler : SqlMapper.TypeHandler<Vector?>
    {
        public override void SetValue(IDbDataParameter parameter, Vector? value) => parameter.Value = value;

        public override Vector? Parse(object value) => (Vector)value;
    }
}
