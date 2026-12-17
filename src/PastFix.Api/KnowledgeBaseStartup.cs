using Microsoft.Extensions.AI;
using Npgsql;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Embeddings;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// Builds the knowledge bases (<see cref="SearchModes"/>) the API serves, from Postgres, before the first request. Any setting,
/// database or data problem stops startup with a message that says what to do, instead of failing requests later.
/// </summary>
public static class KnowledgeBaseStartup
{
    /// <summary>When true (Development), the data folder is loaded into the database first, as the load command does.</summary>
    public const string LoadDataFolderSetting = "Database:LoadDataFolderOnStartup";

    /// <summary>
    /// How old a usage row still 'started' must be before startup calls it abandoned. Well above the 60 second total
    /// timeout of an answer, so another running instance's answer is never touched.
    /// </summary>
    public static readonly TimeSpan AbandonedAnswerAge = TimeSpan.FromMinutes(10);

    /// <summary>Only for tests that deliberately serve as the owner. Never set in production or launchSettings.</summary>
    public const string AllowPrivilegedLoginSetting = "Database:AllowPrivilegedLogin";

    private const string StartDatabase = "Start the local database with `docker compose up -d`";

    /// <summary>
    /// Registers the knowledge bases and search status, which <see cref="InitializeAsync"/> fills in before the app
    /// runs, the query embedder that hybrid mode uses, and the database. Tests replace <see cref="IQueryEmbedder"/>.
    /// </summary>
    public static IServiceCollection AddKnowledgeBase(this IServiceCollection services)
    {
        // One data source for the app's lifetime: startup reads the knowledge base through it, answers write usage rows.
        services.AddSingleton(sp => Database.CreateDataSource(ConnectionStringFrom(sp.GetRequiredService<IConfiguration>())));

        services.AddSingleton<Holder>();
        services.AddSingleton(sp => sp.GetRequiredService<Holder>().Modes
            ?? throw new InvalidOperationException("The knowledge base was used before it was loaded."));
        services.AddSingleton(sp => sp.GetRequiredService<Holder>().Status
            ?? throw new InvalidOperationException("The search status was used before the knowledge base was loaded."));

        // Only resolved in hybrid mode, so keyword mode never needs a key.
        services.AddHttpClient(nameof(OpenRouterEmbeddingGenerator));
        services.AddSingleton<IQueryEmbedder>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var model = OpenRouterModelFrom(config);
            var openRouter = config.GetSection(OpenRouterOptions.SectionName).Get<OpenRouterOptions>() ?? new OpenRouterOptions();
            if (string.IsNullOrWhiteSpace(openRouter.ApiKey))
            {
                throw new InvalidOperationException(
                    "Search:Mode is hybrid, but OpenRouter:ApiKey is not set. Set the key (user-secrets locally, an "
                    + "environment variable or Key Vault in production), or set Search:Mode=keyword.");
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(OpenRouterEmbeddingGenerator));
            IEmbeddingGenerator<string, Embedding<float>> generator = new OpenRouterEmbeddingGenerator(http, openRouter, model);
            return new EmbeddingGeneratorQueryEmbedder(generator, model.Model);
        });
        return services;
    }

    public static async Task InitializeAsync(WebApplication app, CancellationToken cancellationToken = default)
    {
        var config = app.Configuration;
        var mode = SearchOptions.From(config).Mode;

        // Settings first, before the database: a hybrid setup without a key or with an unknown model stops here.
        HybridSearchOptions? hybrid = null;
        if (mode == SearchMode.Hybrid)
        {
            var model = OpenRouterModelFrom(config).Measured;
            hybrid = new HybridSearchOptions(app.Services.GetRequiredService<IQueryEmbedder>(), model)
            {
                // The stored vectors must come from this exact version of the model.
                ModelDigest = model.VersionLabel
            };
        }

        // An unknown OpenRouter:ChatModel stops startup too; a missing key only turns answers off.
        var answers = app.Services.GetRequiredService<AnswerAvailability>();

        var connectionString = ConnectionStringFrom(config);
        var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        var where = $"database '{target.Database}' on {target.Host}:{target.Port}";
        try
        {
            if (config.GetValue<bool>(LoadDataFolderSetting))
            {
                var owner = config.GetConnectionString(Database.OwnerConnectionStringName);
                if (string.IsNullOrWhiteSpace(owner))
                {
                    throw new InvalidOperationException(
                        $"{LoadDataFolderSetting} is set, but ConnectionStrings:{Database.OwnerConnectionStringName} is not. Migrations and "
                        + $"loading run as the database owner, never as the app login. Set it, or unset {LoadDataFolderSetting} and run "
                        + $"`{Database.LoadCommand}`.");
                }

                var dataRoot = DataFolder.Resolve(config["DataPath"]);
                var clients = DataLoader.ReadDataFolder(dataRoot);

                // The app login is the user of ConnectionStrings:PastFix, unless that is the owner itself.
                var appLogin = target.Username;
                await using (var ownerSource = Database.CreateDataSource(owner))
                {
                    var ownerUser = new NpgsqlConnectionStringBuilder(owner).Username;
                    await DataLoader.MigrateAndLoadAsync(
                        ownerSource, clients, string.Equals(appLogin, ownerUser, StringComparison.Ordinal) ? null : appLogin, cancellationToken);
                }

                app.Logger.LogInformation("Loaded {Count} clients from {DataRoot} into the {Where}.", clients.Count, dataRoot, where);
            }

            if (!config.GetValue<bool>(AllowPrivilegedLoginSetting))
            {
                await RequireUnprivilegedLoginAsync(dataSource, target.Username, cancellationToken);
            }

            // Answers whose process died leave 'started' rows; close the old ones (the tables exist by now).
            var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var swept = await UsageStore.CancelAbandonedAsync(dataSource, now - AbandonedAnswerAge, now, cancellationToken);
            if (swept > 0)
            {
                app.Logger.LogWarning("Marked {Count} usage rows left 'started' by an earlier run as cancelled.", swept);
            }

            // Only the configured model's vectors are read; keyword mode reads none.
            var rows = await KnowledgeStore.ReadAsync(dataSource, hybrid?.Model, cancellationToken);
            var holder = app.Services.GetRequiredService<Holder>();
            // Keyword is always built (it ignores vectors), so it works while the embedding service is down.
            var keyword = KnowledgeBase.Build(rows);
            holder.Modes = new SearchModes(mode, keyword, hybrid is null ? null : KnowledgeBase.Build(rows, hybrid));
            holder.Status = new SearchStatus(mode, hybrid?.Model.Name);
            app.Logger.LogInformation(
                "Serving {Count} clients from the {Where}, {Mode} search by default{Model}. {Answers}",
                keyword.Clients.Count, where, mode.ToString().ToLowerInvariant(),
                hybrid is null ? "" : $" with {hybrid.Model.Name}",
                answers.Enabled ? $"Answers with {answers.Model!.Name}." : answers.Unavailable);
        }
        // The sweep's function or a table is missing: the schema was never applied, or is older than this build.
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedFunction)
        {
            throw new InvalidOperationException(
                $"The {where} has no PastFix tables, or its schema is older than this build. Bring it up to date with "
                + $"`{Database.LoadCommand}` (as the owner), or set {LoadDataFolderSetting} to true.", ex);
        }
        catch (NpgsqlException ex) when (ex is not PostgresException)
        {
            // Not an error from the server, so the server wasn't reached: refused, unknown host or timed out.
            throw new InvalidOperationException($"Could not reach the {where}. {StartDatabase}, or check ConnectionStrings:{Database.ConnectionStringName}.", ex);
        }
    }

    /// <summary>
    /// Row-level security does not apply to a superuser, a BYPASSRLS role or a table's owner, so serving as one would
    /// silently turn client isolation off in the database. One wrong connection string is all it takes.
    /// </summary>
    private static async Task RequireUnprivilegedLoginAsync(NpgsqlDataSource dataSource, string? username, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            select r.rolsuper or r.rolbypassrls,
                   exists (select from pg_tables t where t.schemaname = 'public' and t.tableowner = current_user)
            from pg_roles r where r.rolname = current_user
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken) && (reader.GetBoolean(0) || reader.GetBoolean(1)))
        {
            throw new InvalidOperationException(
                $"ConnectionStrings:{Database.ConnectionStringName} connects as '{username}', which is a superuser, bypasses row-level "
                + "security or owns the PastFix tables, so client isolation in the database would not apply. Serve as the app login "
                + $"(pastfix_api) and keep the owner in ConnectionStrings:{Database.OwnerConnectionStringName}.");
        }
    }

    private static string ConnectionStringFrom(IConfiguration config)
    {
        var connectionString = config.GetConnectionString(Database.ConnectionStringName);
        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException(
                $"ConnectionStrings:{Database.ConnectionStringName} is not set. {StartDatabase} and run in Development, "
                + "or set the connection string.")
            : connectionString;
    }

    /// <summary>OpenRouter:EmbeddingModel, which must be one of the measured OpenRouter models.</summary>
    private static OpenRouterModel OpenRouterModelFrom(IConfiguration config)
    {
        var slug = config[$"{OpenRouterOptions.SectionName}:{nameof(OpenRouterOptions.EmbeddingModel)}"];
        try
        {
            return OpenRouterModels.ForSlug(slug ?? "");
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"OpenRouter:EmbeddingModel is '{slug}'. {ex.Message}", ex);
        }
    }

    private sealed class Holder
    {
        public SearchModes? Modes { get; set; }

        public SearchStatus? Status { get; set; }
    }
}
