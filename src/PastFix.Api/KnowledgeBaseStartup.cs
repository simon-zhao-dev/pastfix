using Microsoft.Extensions.AI;
using Npgsql;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Embeddings;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// Builds the knowledge bases (<see cref="SearchModes"/>) the API serves, from the snapshot or from Postgres, and restores
/// the usage ledger, before the first request. Any setting, database or data problem stops startup with a message that
/// says what to do, instead of failing requests later.
/// </summary>
public static partial class KnowledgeBaseStartup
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

    /// <summary>The load the knowledge snapshot must match (an app setting on App Service, set by the load workflow).</summary>
    public const string LoadIdSetting = "PASTFIX_LOAD_ID";

    /// <summary>The highest migration the database has (set by the load workflow). Behind this build's: degraded mode.</summary>
    public const string SchemaVersionSetting = "PASTFIX_SCHEMA_VERSION";

    private const string StartDatabase = "Start the local database with `docker compose up -d`";

    /// <summary>
    /// Registers the knowledge bases and search status, which <see cref="InitializeAsync"/> fills in before the app
    /// runs, the query embedder that hybrid mode uses, and the database. Tests replace <see cref="IQueryEmbedder"/>.
    /// </summary>
    public static IServiceCollection AddKnowledgeBase(this IServiceCollection services)
    {
        // One data source for the app's lifetime: startup reads the knowledge base through it, answers write usage rows.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return Database.CreateDataSource(AppConnectionString(config), config.GetValue<bool>(Database.PoolerSetting));
        });
        services.AddSingleton<DatabaseActivity>();
        services.AddSingleton(sp => StateDirectory.From(sp.GetRequiredService<IConfiguration>()));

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
                    + "environment variable elsewhere, the app setting OpenRouter__ApiKey on App Service), or set Search:Mode=keyword.");
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(OpenRouterEmbeddingGenerator));
            IEmbeddingGenerator<string, Embedding<float>> generator = new OpenRouterEmbeddingGenerator(http, openRouter, model);
            return new EmbeddingGeneratorQueryEmbedder(generator, model.Model);
        });
        return services;
    }

    /// <summary>
    /// Startup (plan 3.5): read the state file; take the knowledge base from the snapshot when PASTFIX_LOAD_ID names one
    /// that checks out, else read it from the database under row-level security and write a new snapshot; start in
    /// degraded mode when PASTFIX_SCHEMA_VERSION is behind; seed today's spend from the database only when there is no
    /// usable state file. With a matching snapshot and a state file, startup doesn't touch the database (except for the
    /// weekly touch).
    /// </summary>
    public static async Task InitializeAsync(WebApplication app, CancellationToken cancellationToken = default)
    {
        var config = app.Configuration;
        var mode = SearchOptions.From(config).Mode;

        // Settings first, before the database: limits that aren't positive, and a hybrid setup without a key or with an
        // unknown model, stop here.
        app.Services.GetRequiredService<LimitSettings>();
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
        var loadIdSetting = LoadIdFrom(config);
        var requiredSchema = SchemaMigrator.Scripts[^1].Version;
        var schemaSetting = SchemaVersionFrom(config);
        var degraded = schemaSetting < requiredSchema;

        var target = new NpgsqlConnectionStringBuilder(ConnectionStringFrom(config));
        var where = $"database '{target.Database}' on {target.Host}:{target.Port}";
        var directory = app.Services.GetRequiredService<StateDirectory>();
        var database = app.Services.GetRequiredService<DatabaseActivity>();
        var ledger = app.Services.GetRequiredService<UsageLedger>();
        var pauses = app.Services.GetRequiredService<AnswerPauses>();
        var time = app.Services.GetRequiredService<TimeProvider>();
        if (directory.Temporary)
        {
            app.Lifetime.ApplicationStopped.Register(() => DeleteQuietly(directory.Path));
        }

        var startedAt = time.GetTimestamp();
        var wakesAtStart = database.Wakes;
        var loadedNow = await LoadDataFolderIfSetAsync(app, target, where, cancellationToken);

        // 1. The state file.
        var state = await StateFile.ReadAsync(directory.Path);
        if (state is null && StateFile.Exists(directory.Path))
        {
            app.Logger.LogWarning("Neither {State} nor its .prev copy passes its checks; today's spend is seeded from the database.",
                directory.StateFilePath);
        }

        var stateDone = time.GetTimestamp();

        // 2. The knowledge base: the snapshot when it matches the setting (never right after a load), else the database.
        IReadOnlyList<ClientData>? rows = null;
        var source = "";
        if (!loadedNow && hybrid is null && loadIdSetting is { } loadId)
        {
            rows = KnowledgeSnapshot.TryRead(directory.SnapshotPath(loadId), loadId);
            source = $"the snapshot of load {loadId}";
            if (rows is null)
            {
                app.Logger.LogInformation("No usable snapshot of load {LoadId}: reading the {Where} once.", loadId, where);
            }
        }

        if (rows is null)
        {
            try
            {
                rows = await ReadDatabaseAsync(app, database, directory, hybrid, loadIdSetting, degraded, time, where, cancellationToken);
                source = $"the {where}";
            }
            catch (Exception ex) when (DatabaseActivity.IsUnreachable(ex))
            {
                // Neon's compute may be used up for the month: search from the newest snapshot, answers paused.
                if (hybrid is not null || NewestSnapshot(directory) is not { } fallback)
                {
                    throw Unreachable(where, ex);
                }

                app.Logger.LogError("Could not reach the {Where} ({Message}). Serving search from {Snapshot}; answers are paused.",
                    where, ex.Message, fallback.Path);
                rows = fallback.Rows;
                source = $"the snapshot of load {fallback.LoadId} (the database is unreachable)";
                database.Pause();
            }
        }

        var knowledgeDone = time.GetTimestamp();

        // 3. Degraded mode, and 4. the spend: from the state file, or from the database when there is none.
        if (degraded)
        {
            pauses.UpdatePending = true;
            if (state is not null)
            {
                ledger.Restore(state, writable: false);
            }
            else
            {
                ledger.ReadOnly();
            }

            app.Logger.LogWarning(
                "{Setting} is {Version}, but this build needs schema {Required}: answers are paused (update-pending) until the "
                + "load workflow migrates the database and updates the setting. Search works.",
                SchemaVersionSetting, schemaSetting, requiredSchema);
        }
        else if (state is not null)
        {
            ledger.Restore(state);
        }
        else if (!database.Paused)
        {
            await SeedAsync(app, ledger, database, time, where, cancellationToken);
        }

        // A login the state file doesn't record as checked (a first start, or a changed connection string) is checked
        // before serving, even from the snapshot: a privileged one stops startup here.
        if (!degraded && !database.Paused && !database.LoginChecked)
        {
            try
            {
                await database.EnsureLoginCheckedAsync(cancellationToken);
            }
            catch (Exception ex) when (DatabaseActivity.IsUnreachable(ex))
            {
                // Checked by the recovery's first call instead; until then answers wait.
                app.Logger.LogError("Could not reach the {Where} to check the login ({Message}); answers are paused.", where, ex.Message);
                database.Pause();
            }
        }

        if (!degraded && !database.Paused && database.NeedsWeeklyTouch)
        {
            await WeeklyTouchAsync(app, database);
        }

        var spendDone = time.GetTimestamp();

        // So the next start finds today's spend (and the touch) without the database. A failure pauses answers.
        await ledger.TrySaveAsync();

        // Rows an earlier process left pending go out now if startup woke the database anyway, or if they have waited 30
        // minutes and the last flush was 30 minutes ago: F1 unloads after 20 idle minutes, so a short visit's usage is
        // flushed by the next start.
        if (ledger.Mode == LedgerMode.Writable && !database.Paused && ((database.IsAwake && ledger.Pending.Count > 0) || ledger.FlushDue))
        {
            try
            {
                await ledger.FlushAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                app.Logger.LogWarning("Could not flush the pending usage at startup ({Message}); the next flush will.", ex.Message);
            }
        }

        var holder = app.Services.GetRequiredService<Holder>();
        // Keyword is always built (it ignores vectors), so it works while the embedding service is down.
        var keyword = KnowledgeBase.Build(rows);
        holder.Modes = new SearchModes(mode, keyword, hybrid is null ? null : KnowledgeBase.Build(rows, hybrid));
        holder.Status = new SearchStatus(mode, hybrid?.Model.Name);
        LogPhases(
            app.Logger, Milliseconds(time, startedAt, stateDone), Milliseconds(time, stateDone, knowledgeDone),
            Milliseconds(time, knowledgeDone, spendDone), Milliseconds(time, startedAt, time.GetTimestamp()), source,
            database.Wakes > wakesAtStart);
        app.Logger.LogInformation(
            "Serving {Count} clients from {Source}, {Mode} search by default{Model}. {Answers}",
            keyword.Clients.Count, source, mode.ToString().ToLowerInvariant(),
            hybrid is null ? "" : $" with {hybrid.Model.Name}",
            answers.Enabled ? $"Answers with {answers.Model!.Name}." : answers.Unavailable);
    }

    private static int Milliseconds(TimeProvider time, long from, long to) => (int)Math.Round(time.GetElapsedTime(from, to).TotalMilliseconds);

    // Where startup's time went, in counts only: the state file, the knowledge base (snapshot or database), then the
    // login check, the spend and the weekly touch.
    [LoggerMessage(EventId = 1, EventName = "StartupPhases", Level = LogLevel.Information,
        Message = "Startup phases: state file {StateFileMs} ms, knowledge base {KnowledgeMs} ms from {Source}, spend and login "
        + "{SpendMs} ms; total {TotalMs} ms; database woken: {Woke}")]
    private static partial void LogPhases(ILogger logger, int stateFileMs, int knowledgeMs, int spendMs, int totalMs, string source, bool woke);

    // When Database:LoadDataFolderOnStartup is set (Development): migrate and load data/ as the owner, as `load` does.
    private static async Task<bool> LoadDataFolderIfSetAsync(
        WebApplication app, NpgsqlConnectionStringBuilder target, string where, CancellationToken cancellationToken)
    {
        var config = app.Configuration;
        if (!config.GetValue<bool>(LoadDataFolderSetting))
        {
            return false;
        }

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
        try
        {
            // The app login is the user of ConnectionStrings:PastFix, unless that is the owner itself.
            var appLogin = target.Username;
            await using var ownerSource = Database.CreateDataSource(owner);
            var ownerUser = new NpgsqlConnectionStringBuilder(owner).Username;
            await DataLoader.MigrateAndLoadAsync(
                ownerSource, clients, string.Equals(appLogin, ownerUser, StringComparison.Ordinal) ? null : appLogin, cancellationToken);
        }
        catch (NpgsqlException ex) when (ex is not PostgresException)
        {
            throw Unreachable(where, ex);
        }

        app.Logger.LogInformation("Loaded {Count} clients from {DataRoot} into the {Where}.", clients.Count, dataRoot, where);
        return true;
    }

    /// <summary>
    /// The first start after a load (or without PASTFIX_LOAD_ID): the knowledge base under row-level security, one client
    /// at a time, then a snapshot named after the newest load in the database. Only keyword mode is snapshotted: hybrid
    /// mode always reads the database, vectors included.
    /// </summary>
    private static async Task<IReadOnlyList<ClientData>> ReadDatabaseAsync(
        WebApplication app, DatabaseActivity database, StateDirectory directory, HybridSearchOptions? hybrid, Guid? loadIdSetting,
        bool degraded, TimeProvider time, string where, CancellationToken cancellationToken)
    {
        try
        {
            if (degraded)
            {
                // An older schema: only the knowledge tables, which every schema has. No sweep, no snapshot.
                return await database.RunAsync((source, ct) => KnowledgeStore.ReadAsync(source, hybrid?.Model, ct), cancellationToken);
            }

            // Answers whose process died under M2 can have left 'started' rows; close the old ones.
            var now = time.GetUtcNow();
            var swept = await database.RunAsync(
                (source, ct) => UsageStore.CancelAbandonedAsync(source, now - AbandonedAnswerAge, now, ct), cancellationToken);
            if (swept > 0)
            {
                app.Logger.LogWarning("Marked {Count} usage rows left 'started' by an earlier run as cancelled.", swept);
            }

            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var startup = await database.RunAsync((source, ct) => UsageStore.StartupStateAsync(source, today, ct), cancellationToken);

            // Only the configured model's vectors are read; keyword mode reads none.
            var rows = await database.RunAsync((source, ct) => KnowledgeStore.ReadAsync(source, hybrid?.Model, ct), cancellationToken);

            if (loadIdSetting is { } expected && startup.LoadId != expected)
            {
                app.Logger.LogWarning(
                    "{Setting} is {Expected}, but the newest load in the database is {Actual}. Serving the database's data; until "
                    + "the setting names the database's load, every start reads the database again.",
                    LoadIdSetting, expected, startup.LoadId?.ToString() ?? "none");
            }

            if (hybrid is null && startup.LoadId is { } loadId)
            {
                WriteSnapshot(app, directory, loadId, rows);
            }

            return rows;
        }
        // The sweep's function or a table is missing: the schema was never applied, or is older than this build.
        catch (PostgresException ex) when (ex.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.UndefinedFunction)
        {
            throw new InvalidOperationException(
                $"The {where} has no PastFix tables, or its schema is older than this build. Bring it up to date with "
                + $"`{Database.LoadCommand}` (as the owner), or set {LoadDataFolderSetting} to true.", ex);
        }
    }

    private static void WriteSnapshot(WebApplication app, StateDirectory directory, Guid loadId, IReadOnlyList<ClientData> rows)
    {
        var path = directory.SnapshotPath(loadId);
        try
        {
            KnowledgeSnapshot.Write(path, loadId, rows);
            foreach (var (_, old) in directory.Snapshots().Where(s => s.LoadId != loadId))
            {
                DeleteQuietly(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the next start's speed depends on it.
            app.Logger.LogWarning("Could not write the snapshot {Path}: {Message}", path, ex.Message);
        }
    }

    // No usable state file: today's spend and quota totals from the database (at most 30 minutes behind).
    private static async Task SeedAsync(
        WebApplication app, UsageLedger ledger, DatabaseActivity database, TimeProvider time, string where, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        try
        {
            ledger.Seed(await database.RunAsync((source, ct) => UsageStore.StartupStateAsync(source, today, ct), cancellationToken));
        }
        catch (Exception ex) when (DatabaseActivity.IsUnreachable(ex))
        {
            // The knowledge base came from the snapshot, but today's spend isn't known: answers wait for the database.
            app.Logger.LogError("Could not reach the {Where} to seed today's spend ({Message}); answers are paused.", where, ex.Message);
            database.Pause();
        }
    }

    private static async Task WeeklyTouchAsync(WebApplication app, DatabaseActivity database)
    {
        try
        {
            await database.TouchAsync();
            app.Logger.LogInformation("Weekly touch: the database had not been reached for {Days} days.", DatabaseActivity.WeeklyTouchAfter.TotalDays);
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            app.Logger.LogWarning("The weekly touch could not reach the database: {Message}", ex.Message);
        }
    }

    // The newest snapshot that checks out, whatever its load: what search falls back to when the database is unreachable.
    private static (Guid LoadId, string Path, IReadOnlyList<ClientData> Rows)? NewestSnapshot(StateDirectory directory)
    {
        foreach (var (loadId, path) in directory.Snapshots())
        {
            if (KnowledgeSnapshot.TryRead(path, loadId) is { } rows)
            {
                return (loadId, path, rows);
            }
        }

        return null;
    }

    /// <summary>PASTFIX_LOAD_ID: the load the snapshot must match, set by the load workflow. Null when unset.</summary>
    private static Guid? LoadIdFrom(IConfiguration config)
    {
        var value = config[LoadIdSetting];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Guid.TryParse(value, out var id)
            ? id
            : throw new InvalidOperationException($"{LoadIdSetting} is '{value}', which is not a load ID (a UUID). The load command prints it.");
    }

    /// <summary>PASTFIX_SCHEMA_VERSION: the highest migration applied, set by the load workflow. Null when unset.</summary>
    private static int? SchemaVersionFrom(IConfiguration config)
    {
        var value = config[SchemaVersionSetting];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version)
            ? version
            : throw new InvalidOperationException($"{SchemaVersionSetting} is '{value}', which is not a schema version. The load command prints it.");
    }

    // The server wasn't reached (refused, unknown host or timed out), or it refused for a limit (IsUnreachable).
    private static InvalidOperationException Unreachable(string where, Exception ex) =>
        new($"Could not reach the {where}. {StartDatabase}, or check ConnectionStrings:{Database.ConnectionStringName}.", ex);

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the system's temp cleanup.
        }
    }

    /// <summary>
    /// The API's connection string as the data source uses it. With <c>Database:Pooler</c> on (the demo, through Neon's
    /// pooled host) TLS is verified and channel binding required, whatever the string says (plan 5.4).
    /// </summary>
    public static string AppConnectionString(IConfiguration config)
    {
        var connectionString = ConnectionStringFrom(config);
        return config.GetValue<bool>(Database.PoolerSetting) ? Database.RequireVerifiedTls(connectionString) : connectionString;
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
