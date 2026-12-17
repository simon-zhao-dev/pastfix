using Dapper;
using Npgsql;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// Row-level security, seen from the API's login (pastfix_api, a member of pastfix_app) against a database the owner
/// loaded: a client's rows are visible only inside a transaction that set that client, the knowledge tables are
/// read-only, and usage rows of every client are readable only through the security definer functions.
/// </summary>
public class RowLevelSecurityTests(LoadedDatabase db) : IClassFixture<LoadedDatabase>
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    // Every table with a client_id column. The client directory (clients) is the one table readable without one.
    private static readonly string[] ClientTables = ["runbooks", "runbook_sections", "tickets", "embedding_sets", "embeddings", "answer_usage"];

    private static readonly string[] KnowledgeTables = ["clients", "runbooks", "runbook_sections", "tickets", "embedding_sets", "embeddings"];

    public static TheoryData<string> Models() => new(EmbeddingModels.Measured.Select(m => m.Slug));

    [Fact]
    public async Task App_role_is_not_owner_superuser_or_bypassrls()
    {
        await using var connection = await db.AppDataSource.OpenConnectionAsync();

        Assert.Equal(PostgresDatabase.AppLogin, await connection.ExecuteScalarAsync<string>("select current_user"));
        var roles = (await connection.QueryAsync<(string Name, bool Super, bool BypassRls, bool Login)>(
            "select rolname, rolsuper, rolbypassrls, rolcanlogin from pg_roles where rolname in ('pastfix_app', 'pastfix_api') order by rolname")).ToList();
        Assert.Equal([("pastfix_api", false, false, true), ("pastfix_app", false, false, false)], roles);
        Assert.True(await connection.ExecuteScalarAsync<bool>("select pg_has_role('pastfix_api', 'pastfix_app', 'member')"));

        // Owning a table would bypass its policies; owning a function would make the security definers run as it.
        Assert.Equal(0L, await connection.ExecuteScalarAsync<long>(
            """
            select (select count(*) from pg_class c join pg_roles r on r.oid = c.relowner where r.rolname in ('pastfix_app', 'pastfix_api'))
                 + (select count(*) from pg_proc p join pg_roles r on r.oid = p.proowner where r.rolname in ('pastfix_app', 'pastfix_api'))
            """));
    }

    [Fact]
    public async Task Every_table_with_a_client_id_column_has_row_level_security()
    {
        await using var connection = await db.DataSource.OpenConnectionAsync();
        var tables = (await connection.QueryAsync<(string Name, bool Enabled, bool Forced, bool HasPolicy)>(
            """
            select c.relname, c.relrowsecurity, c.relforcerowsecurity, exists (select 1 from pg_policy p where p.polrelid = c.oid)
            from pg_class c join pg_namespace n on n.oid = c.relnamespace
            where n.nspname = 'public' and c.relkind in ('r', 'p')
              and (c.relname = 'clients' or exists (
                  select 1 from pg_attribute a where a.attrelid = c.oid and a.attname = 'client_id' and not a.attisdropped))
            order by c.relname
            """)).ToList();

        Assert.Superset(ClientTables.Append("clients").ToHashSet(), tables.Select(t => t.Name).ToHashSet());
        // A new table with a client_id column and no row-level security fails here.
        Assert.All(tables, t => Assert.True(t.Enabled && t.HasPolicy, $"{t.Name} has no row-level security"));
        // Not forced: the owner loads every client.
        Assert.All(tables, t => Assert.False(t.Forced, $"{t.Name} forces row-level security on its owner"));
    }

    [Fact]
    public async Task Without_a_client_set_every_client_table_returns_no_rows()
    {
        await InsertUsageAsOwner("dental-clinic");

        foreach (var table in ClientTables)
        {
            Assert.True(await OwnerCount(table, clientId: null) > 0, $"{table} has no rows to hide");

            await using var connection = await db.AppDataSource.OpenConnectionAsync();
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>($"select count(*) from {table}"));

            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync("select set_config('pastfix.client_id', '', true)", transaction: transaction);
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>($"select count(*) from {table}", transaction: transaction));
        }

        // The stated exception: the client directory that GET /api/clients serves.
        await using var directory = await db.AppDataSource.OpenConnectionAsync();
        Assert.Equal(5L, await directory.ExecuteScalarAsync<long>("select count(*) from clients"));
    }

    [Fact]
    public async Task With_a_client_set_only_that_clients_rows_are_visible()
    {
        await InsertUsageAsOwner("dental-clinic");
        await InsertUsageAsOwner("law-office");
        var clients = await OwnerClientIds();
        Assert.Equal(5, clients.Count);

        foreach (var clientId in clients)
        {
            await using var connection = await db.AppDataSource.OpenConnectionAsync();
            await using var transaction = await Database.BeginClientTransactionAsync(connection, clientId);
            foreach (var table in ClientTables)
            {
                // No where clause: the policy alone narrows the table to exactly this client's rows.
                var visible = await connection.ExecuteScalarAsync<long>($"select count(*) from {table}", transaction: transaction);
                Assert.Equal(await OwnerCount(table, clientId), visible);
            }

            Assert.True(await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction) > 0);
        }
    }

    [Fact]
    public async Task The_client_setting_does_not_outlive_its_transaction()
    {
        // One physical connection, and no reset when it goes back to the pool: what a transaction-mode pooler does.
        var single = new NpgsqlConnectionStringBuilder(db.Logins.App) { MaxPoolSize = 1, NoResetOnClose = true }.ConnectionString;
        await using var pool = Database.CreateDataSource(single);

        int backend;
        await using (var connection = await pool.OpenConnectionAsync())
        {
            await using var transaction = await Database.BeginClientTransactionAsync(connection, "dental-clinic");
            backend = await connection.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: transaction);
            Assert.True(await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction) > 0);
            await transaction.CommitAsync();
        }

        await using (var connection = await pool.OpenConnectionAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(backend, await connection.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: transaction));
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction));
            Assert.True(string.IsNullOrEmpty(await connection.ExecuteScalarAsync<string?>(
                "select current_setting('pastfix.client_id', true)", transaction: transaction)));
        }
    }

    [Fact]
    public async Task App_role_cannot_write_knowledge_tables()
    {
        foreach (var table in KnowledgeTables)
        {
            var key = table == "clients" ? "id" : "client_id";
            foreach (var sql in new[]
                     {
                         $"insert into {table} default values", $"update {table} set {key} = {key}", $"delete from {table}",
                         $"truncate {table} cascade",
                     })
            {
                await AssertRefused(sql);
            }
        }

        // Usage rows are written, never deleted.
        await AssertRefused("delete from answer_usage");
        await AssertRefused("truncate answer_usage");

        async Task AssertRefused(string sql)
        {
            await using var connection = await db.AppDataSource.OpenConnectionAsync();
            await using var transaction = await Database.BeginClientTransactionAsync(connection, "dental-clinic");
            var error = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(sql, transaction: transaction));
            Assert.True(error.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{sql}: {error.SqlState} {error.MessageText}");
        }
    }

    [Fact]
    public async Task Usage_insert_for_another_client_is_refused()
    {
        await using var usage = await UsageDatabase.CreateAsync();
        await UsageStore.StartAsync(usage.App, Start("dental-clinic"));

        await using var connection = await usage.App.OpenConnectionAsync();
        await using var transaction = await Database.BeginClientTransactionAsync(connection, "dental-clinic");
        var error = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(
            """
            insert into answer_usage (id, client_id, created_at, status, search_mode, chat_model, sources_sent, model_called)
            values (@id, 'law-office', @Noon, 'started', 'keyword', 'm', 0, false)
            """,
            new { id = Guid.NewGuid(), Noon }, transaction));

        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        Assert.Contains("row-level security", error.MessageText);
        Assert.Equal(new[] { "dental-clinic" }, await usage.OwnerClientIds());
    }

    [Fact]
    public async Task Usage_rows_of_another_client_cannot_be_updated()
    {
        await using var usage = await UsageDatabase.CreateAsync();
        var start = Start("dental-clinic");
        await UsageStore.StartAsync(usage.App, start);

        await Assert.ThrowsAsync<InvalidOperationException>(() => UsageStore.FinishAsync(usage.App, start.Id, "law-office", End(0.5m)));

        // Without the store's own client filter, the policy alone still hides the row.
        await using (var connection = await usage.App.OpenConnectionAsync())
        {
            await using var transaction = await Database.BeginClientTransactionAsync(connection, "law-office");
            Assert.Equal(0, await connection.ExecuteAsync("update answer_usage set status = 'failed'", transaction: transaction));
            await transaction.CommitAsync();
        }

        Assert.Equal("started", await usage.OwnerStatus(start.Id));
        await UsageStore.FinishAsync(usage.App, start.Id, "dental-clinic", End(0.5m));
        Assert.Equal("completed", await usage.OwnerStatus(start.Id));
    }

    [Fact]
    public async Task Cross_client_usage_is_readable_only_through_the_functions()
    {
        await using var usage = await UsageDatabase.CreateAsync();
        var day = DateOnly.FromDateTime(Noon.UtcDateTime);
        await Record("dental-clinic", Noon, 0.5m);
        await Record("dental-clinic", Noon.AddDays(-1), 4m); // yesterday: outside today's figures
        await Record("law-office", Noon.AddHours(1), 0.25m);
        var running = Start("law-office", Noon.AddHours(2));
        await UsageStore.StartAsync(usage.App, running);

        await using (var connection = await usage.App.OpenConnectionAsync())
        {
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>("select count(*) from answer_usage"));

            var state = await connection.QuerySingleAsync<(Guid? LoadId, int SchemaVersion, decimal CostUsd)>(
                "select load_id, schema_version, cost_usd from startup_state(@day)", new { day });
            Assert.Equal((null, SchemaMigrator.Scripts[^1].Version, 0.75m), state);
        }

        // The daily cap: known cost since midnight, plus a reserve for each answer still running.
        var midnight = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        Assert.Equal(0.76m, await UsageStore.SumCostAsync(usage.App, midnight, reservePerRunning: 0.01m));
        Assert.Equal(4.75m, await UsageStore.SumCostAsync(usage.App, midnight.AddDays(-1), reservePerRunning: 0m));

        var report = (await UsageStore.UsageReportAsync(usage.App, day, day)).ToDictionary(r => r.ClientId);
        Assert.Equal(["dental-clinic", "law-office"], report.Keys.Order());
        Assert.Equal((day, "hybrid", 1L, 1L, 0L, 0.5m), Summary(report["dental-clinic"]));
        Assert.Equal((day, "hybrid", 2L, 1L, 1L, 0.25m), Summary(report["law-office"]));
        Assert.Equal(1200L, report["law-office"].InputTokens);
        Assert.Equal(640d, report["law-office"].FirstTokenP50Ms);

        // The startup sweep reaches every client's rows too.
        Assert.Equal(1, await UsageStore.CancelAbandonedAsync(usage.App, Noon.AddHours(3), Noon.AddHours(3)));
        var swept = Assert.Single(await UsageStore.UsageReportAsync(usage.App, day, day), r => r.ClientId == "law-office");
        Assert.Equal((0L, 1L), (swept.Running, swept.Abandoned));

        async Task Record(string clientId, DateTimeOffset at, decimal cost)
        {
            var start = Start(clientId, at);
            await UsageStore.StartAsync(usage.App, start);
            await UsageStore.FinishAsync(usage.App, start.Id, clientId, End(cost));
        }

        static (DateOnly, string, long, long, long, decimal) Summary(UsageReportRow row) =>
            (row.Day, row.SearchMode, row.Answers, row.Answered, row.Running, row.CostUsd);
    }

    [Fact]
    public async Task Flush_as_the_app_role_upserts_by_id_and_keeps_the_greatest_day_totals()
    {
        await using var usage = await UsageDatabase.CreateAsync();
        var day = DateOnly.FromDateTime(Noon.UtcDateTime);
        var row = AnswerUsageRecord.From(Start("dental-clinic"), End(0.5m));
        var other = AnswerUsageRecord.From(Start("law-office"), End(0.25m));
        var flush = new UsageFlush([row, other], [new QuotaDay(day, 1000, 2000)], [new RejectionDay(day, "busy", 3)]);

        // The same flush twice (a crash between the commit and the state file's rewrite), then smaller totals.
        await UsageStore.FlushAsync(usage.App, flush);
        await UsageStore.FlushAsync(usage.App, flush);
        await UsageStore.FlushAsync(usage.App, new UsageFlush([], [new QuotaDay(day, 500, 3000)], [new RejectionDay(day, "busy", 1)]));

        Assert.Equal(["dental-clinic", "law-office"], await usage.OwnerClientIds());
        Assert.Equal("completed", await usage.OwnerStatus(row.Id));
        await using var connection = await usage.App.OpenConnectionAsync();
        var state = await connection.QuerySingleAsync<(decimal CostUsd, long CpuMs, long BytesOut)>(
            "select cost_usd, cpu_ms, bytes_out from startup_state(@day)", new { day });
        Assert.Equal((0.75m, 1000L, 3000L), state);
        Assert.Equal(2L, (await UsageStore.UsageReportAsync(usage.App, day, day)).Sum(r => r.Answers));

        // The counter tables are reached only through the functions.
        foreach (var table in new[] { "quota_usage", "rejected_requests" })
        {
            var ex = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteScalarAsync<long>($"select count(*) from {table}"));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
        }

        Assert.Equal(3, await usage.OwnerScalar<int>("select count from rejected_requests where reason = 'busy'"));
    }

    [Fact]
    public async Task Temp_tables_cannot_shadow_the_tables_the_functions_read()
    {
        await using var usage = await UsageDatabase.CreateAsync();
        var day = DateOnly.FromDateTime(Noon.UtcDateTime);
        var start = Start("dental-clinic");
        await UsageStore.StartAsync(usage.App, start);
        await UsageStore.FinishAsync(usage.App, start.Id, "dental-clinic", End(0.5m));

        // One connection: temp tables live in its session. Without pg_temp last in the functions' search_path, the
        // owner-privileged functions would read these fakes instead of the real tables.
        await using var connection = await usage.App.OpenConnectionAsync();
        await connection.ExecuteAsync(
            """
            create temp table answer_usage (created_at timestamptz, cost_usd numeric, status text, client_id text,
                search_mode text, refused boolean, error_code text, input_tokens int, output_tokens int,
                first_token_ms int, total_ms int, completed_at timestamptz);
            insert into answer_usage (created_at, cost_usd, status, client_id, search_mode)
                values (@Noon, 1000, 'started', 'law-office', 'keyword');
            create temp table data_loads (load_id uuid, loaded_at timestamptz, data_sha256 text);
            insert into data_loads values (gen_random_uuid(), now(), 'fake');
            """,
            new { Noon });

        var midnight = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        Assert.Equal(0.5m, await connection.ExecuteScalarAsync<decimal>(
            "select usage_cost_since(@midnight, 0.01)", new { midnight }));
        var state = await connection.QuerySingleAsync<(Guid? LoadId, decimal CostUsd)>(
            "select load_id, cost_usd from startup_state(@day)", new { day });
        Assert.Equal((null, 0.5m), state);
        Assert.Equal(new[] { "dental-clinic" }, (await connection.QueryAsync<string>(
            "select client_id from usage_report(@day, @day)", new { day })).ToList());
        Assert.Equal(0, await connection.ExecuteScalarAsync<int>(
            "select cancel_abandoned_answers(@later, @later)", new { later = Noon.AddDays(1) }));
    }

    [Fact]
    public async Task Keyword_rankings_read_as_the_app_role_match_the_snapshot()
    {
        var kb = KnowledgeBase.Build(await KnowledgeStore.ReadAsync(db.AppDataSource, model: null));

        var actual = KeywordRankings.Rank(kb);

        Assert.Equal(59, actual.Count);
        Assert.True(KeywordRankings.SameRankings(KeywordRankings.ReadSnapshot(), actual));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public async Task Hybrid_read_as_the_app_role_matches_the_file_library(string slug)
    {
        var model = EmbeddingModels.Measured.Single(m => m.Slug == slug);
        var rows = await KnowledgeStore.ReadAsync(db.AppDataSource, model.Model);
        var questions = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();

        var fromDatabase = KnowledgeBase.Build(rows, new HybridSearchOptions(new StoredQueryEmbedder(questions), model.Model));

        var expected = KeywordRankings.Rank(TestData.HybridWith(model));
        Assert.Equal(59, expected.Count);
        Assert.True(KeywordRankings.SameRankings(expected, KeywordRankings.Rank(fromDatabase)), $"{slug} hybrid ranks differently as the app role");
    }

    [Fact]
    public async Task The_app_login_must_exist_and_be_a_plain_name()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => DataLoader.EnsureAppLoginAsync(db.DataSource, "pastfix_api; drop table clients"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DataLoader.EnsureAppLoginAsync(db.DataSource, "no_such_login"));
    }

    private static AnswerUsageStart Start(string clientId, DateTimeOffset? at = null) =>
        new(Guid.NewGuid(), clientId, at ?? Noon, "hybrid", "mistralai/mistral-small-3.2-24b-instruct", 8, true);

    private static AnswerUsageEnd End(decimal cost) =>
        new(Noon.AddSeconds(3), "completed", "DeepInfra", "gen-abc", 1200, 85, cost, "openrouter", false, false, 2, 1, 640, 2900, null);

    private async Task InsertUsageAsOwner(string clientId) => await UsageStore.StartAsync(db.DataSource, Start(clientId));

    private async Task<long> OwnerCount(string table, string? clientId)
    {
        await using var connection = await db.DataSource.OpenConnectionAsync();
        return await connection.ExecuteScalarAsync<long>(
            $"select count(*) from {table} where @clientId::text is null or client_id = @clientId", new { clientId });
    }

    private async Task<List<string>> OwnerClientIds()
    {
        await using var connection = await db.DataSource.OpenConnectionAsync();
        return (await connection.QueryAsync<string>("select id from clients order by position")).AsList();
    }

    /// <summary>An empty, migrated database of its own, so usage totals see only the test's rows.</summary>
    private sealed class UsageDatabase(NpgsqlDataSource owner, NpgsqlDataSource app) : IAsyncDisposable
    {
        public NpgsqlDataSource App => app;

        public static async Task<UsageDatabase> CreateAsync()
        {
            var logins = await PostgresDatabase.CreateLoginsAsync();
            return new UsageDatabase(Database.CreateDataSource(logins.Owner), Database.CreateDataSource(logins.App));
        }

        public async Task<string> OwnerStatus(Guid id)
        {
            await using var connection = await owner.OpenConnectionAsync();
            return await connection.ExecuteScalarAsync<string>("select status from answer_usage where id = @id", new { id }) ?? "";
        }

        public async Task<List<string>> OwnerClientIds()
        {
            await using var connection = await owner.OpenConnectionAsync();
            return (await connection.QueryAsync<string>("select distinct client_id from answer_usage order by client_id")).AsList();
        }

        public async Task<T> OwnerScalar<T>(string sql)
        {
            await using var connection = await owner.OpenConnectionAsync();
            return (await connection.ExecuteScalarAsync<T>(sql))!;
        }

        public async ValueTask DisposeAsync()
        {
            await owner.DisposeAsync();
            await app.DisposeAsync();
        }
    }
}
