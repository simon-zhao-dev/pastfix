using Npgsql;
using PastFix.Core;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// Builds the one <see cref="KnowledgeBase"/> the API serves, from Postgres, before the first request. Any database or
/// data problem stops startup with a message that says what to do, instead of failing requests later.
/// </summary>
public static class KnowledgeBaseStartup
{
    /// <summary>When true (Development), the data folder is loaded into the database first, as the load command does.</summary>
    public const string LoadDataFolderSetting = "Database:LoadDataFolderOnStartup";

    private const string StartDatabase = "Start the local database with `docker compose up -d`";

    /// <summary>Registers the knowledge base, which <see cref="InitializeAsync"/> fills in before the app runs.</summary>
    public static IServiceCollection AddKnowledgeBase(this IServiceCollection services) =>
        services
            .AddSingleton<Holder>()
            .AddSingleton(sp => sp.GetRequiredService<Holder>().Value
                ?? throw new InvalidOperationException("The knowledge base was used before it was loaded."));

    public static async Task InitializeAsync(WebApplication app, CancellationToken cancellationToken = default)
    {
        var config = app.Configuration;
        var connectionString = config.GetConnectionString(Database.ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{Database.ConnectionStringName} is not set. {StartDatabase} and run in Development, "
                + "or set the connection string.");
        }

        await using var dataSource = Database.CreateDataSource(connectionString);
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        var where = $"database '{target.Database}' on {target.Host}:{target.Port}";
        try
        {
            if (config.GetValue<bool>(LoadDataFolderSetting))
            {
                var dataRoot = DataFolder.Resolve(config["DataPath"]);
                var clients = DataLoader.ReadDataFolder(dataRoot);
                await SchemaMigrator.MigrateAsync(dataSource, cancellationToken);
                await DataLoader.ReplaceAllAsync(dataSource, clients, cancellationToken);
                app.Logger.LogInformation("Loaded {Count} clients from {DataRoot} into the {Where}.", clients.Count, dataRoot, where);
            }

            // Keyword mode: no vectors are read. Hybrid mode arrives with the Search:Mode setting.
            var kb = KnowledgeBase.Build(await KnowledgeStore.ReadAsync(dataSource, model: null, cancellationToken));
            app.Services.GetRequiredService<Holder>().Value = kb;
            app.Logger.LogInformation("Serving {Count} clients from the {Where}, keyword search.", kb.Clients.Count, where);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            throw new InvalidOperationException(
                $"The {where} has no PastFix tables. Load it with `{Database.LoadCommand}`, or set {LoadDataFolderSetting} to true.", ex);
        }
        catch (NpgsqlException ex) when (ex is not PostgresException)
        {
            // Not an error from the server, so the server wasn't reached: refused, unknown host or timed out.
            throw new InvalidOperationException($"Could not reach the {where}. {StartDatabase}, or check ConnectionStrings:{Database.ConnectionStringName}.", ex);
        }
    }

    private sealed class Holder
    {
        public KnowledgeBase? Value { get; set; }
    }
}
