using Dapper;
using Npgsql;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

public class UsageStoreTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private NpgsqlDataSource _db = null!;

    public async Task InitializeAsync() => _db = await PostgresDatabase.CreateAsync();

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private static AnswerUsageStart Start(Guid? id = null, string clientId = "acme-dental", DateTimeOffset? at = null) =>
        new(id ?? Guid.NewGuid(), clientId, at ?? Noon, "hybrid", "mistralai/mistral-small-3.2-24b-instruct", 8, true);

    private static AnswerUsageEnd End(decimal? cost = 0.00012345m, string status = "completed") =>
        new(Noon.AddSeconds(3), status, "DeepInfra", "gen-abc", 1200, 85, cost, cost is null ? null : "openrouter",
            false, false, 2, 1, 640, 2900, null, IdsRemoved: 1);

    [Fact]
    public async Task Start_then_finish_round_trips_every_column()
    {
        var start = Start();
        await UsageStore.StartAsync(_db, start);
        await using (var connection = await _db.OpenConnectionAsync())
        {
            var started = await connection.QuerySingleAsync("select status, completed_at, cost_usd from answer_usage where id = @Id", start);
            Assert.Equal("started", started.status);
            Assert.Null(started.completed_at);
            Assert.Null(started.cost_usd);
        }

        var end = End();
        await UsageStore.FinishAsync(_db, start.Id, start.ClientId, end);

        await using var check = await _db.OpenConnectionAsync();
        var row = await check.QuerySingleAsync("select * from answer_usage where id = @Id", start);
        Assert.Equal(start.ClientId, row.client_id);
        Assert.Equal(start.CreatedAt, new DateTimeOffset((DateTime)row.created_at));
        Assert.Equal(end.CompletedAt, new DateTimeOffset((DateTime)row.completed_at));
        Assert.Equal("completed", row.status);
        Assert.Equal("hybrid", row.search_mode);
        Assert.Equal(start.ChatModel, row.chat_model);
        Assert.Equal("DeepInfra", row.provider);
        Assert.Equal("gen-abc", row.generation_id);
        Assert.Equal(8, row.sources_sent);
        Assert.True(row.model_called);
        Assert.Equal(1200, row.input_tokens);
        Assert.Equal(85, row.output_tokens);
        Assert.Equal(0.00012345m, row.cost_usd);
        Assert.Equal("openrouter", row.cost_source);
        Assert.False(row.refused);
        Assert.False(row.truncated);
        Assert.Equal(2, row.citations_valid);
        Assert.Equal(1, row.citations_dropped);
        Assert.Equal(1, row.ids_removed);
        Assert.Equal(640, row.first_token_ms);
        Assert.Equal(2900, row.total_ms);
        Assert.Null(row.error_code);
    }

    [Fact]
    public async Task Usage_survives_a_data_reload()
    {
        var start = Start();
        await UsageStore.StartAsync(_db, start);
        await UsageStore.FinishAsync(_db, start.Id, start.ClientId, End());

        await DataLoader.ReplaceAllAsync(_db, DataLoader.ReadDataFolder(LoadedDatabase.DataRoot));

        await using var connection = await _db.OpenConnectionAsync();
        Assert.Equal(1L, await connection.ExecuteScalarAsync<long>("select count(*) from answer_usage where id = @Id", start));
    }

    [Fact]
    public async Task Cost_is_summed_since_a_time_with_a_reserve_per_running_answer()
    {
        await Record("acme-dental", Noon.AddDays(-1), 4m); // before the window
        await Record("acme-dental", Noon, 0.5m);
        await Record("acme-dental", Noon.AddHours(1), 0.25m);
        await Record("bay-law", Noon, 2m);
        await Record("bay-law", Noon.AddMinutes(5), null); // no cost known: not counted
        await UsageStore.StartAsync(_db, Start(clientId: "bay-law", at: Noon.AddMinutes(10))); // still running
        await UsageStore.StartAsync(_db, Start(clientId: "bay-law", at: Noon.AddDays(-1))); // running, but before the window

        // Every client: this is the daily cap's figure.
        Assert.Equal(2.75m, await UsageStore.SumCostAsync(_db, Noon, reservePerRunning: 0m));
        Assert.Equal(2.76m, await UsageStore.SumCostAsync(_db, Noon, reservePerRunning: 0.01m));
        Assert.Equal(0m, await UsageStore.SumCostAsync(_db, Noon.AddYears(1), reservePerRunning: 0.01m));

        async Task Record(string clientId, DateTimeOffset at, decimal? cost)
        {
            var start = Start(clientId: clientId, at: at);
            await UsageStore.StartAsync(_db, start);
            await UsageStore.FinishAsync(_db, start.Id, clientId, End(cost));
        }
    }

    [Fact]
    public async Task An_invalid_status_is_rejected()
    {
        var start = Start();
        await UsageStore.StartAsync(_db, start);

        await Assert.ThrowsAsync<ArgumentException>(() => UsageStore.FinishAsync(_db, start.Id, start.ClientId, End(status: "started")));

        // The table's check constraint is the last line of defense, even for code that bypasses the store.
        await using var connection = await _db.OpenConnectionAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            connection.ExecuteAsync("update answer_usage set status = 'done' where id = @Id", start));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task A_client_id_that_is_not_an_id_is_rejected()
    {
        var error = await Assert.ThrowsAsync<PostgresException>(() => UsageStore.StartAsync(_db, Start(clientId: "Robert'; drop")));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task Finishing_a_row_that_was_never_started_fails()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => UsageStore.FinishAsync(_db, Guid.NewGuid(), "acme-dental", End()));
    }

    [Fact]
    public async Task Usage_rows_hold_no_text_columns()
    {
        await using var connection = await _db.OpenConnectionAsync();
        var columns = (await connection.QueryAsync<string>(
            "select column_name from information_schema.columns where table_name = 'answer_usage'")).Order().ToList();

        // Counts only: a question or answer column here would be a decision to store client details.
        var expected = new[]
        {
            "id", "client_id", "created_at", "completed_at", "status", "search_mode", "chat_model", "provider",
            "generation_id", "sources_sent", "model_called", "input_tokens", "output_tokens", "cost_usd", "cost_source",
            "refused", "truncated", "citations_valid", "citations_dropped", "first_token_ms", "total_ms", "error_code", "ids_removed",
        }.Order().ToList();
        Assert.Equal(expected, columns);
    }

    [Fact]
    public async Task Migration_002_applies_on_an_M1_database_without_touching_its_data()
    {
        // Make this database look like milestone 1: 001 applied, loaded with data, no usage table.
        await DataLoader.ReplaceAllAsync(_db, DataLoader.ReadDataFolder(LoadedDatabase.DataRoot));
        await using (var connection = await _db.OpenConnectionAsync())
        {
            await connection.ExecuteAsync("drop table answer_usage; delete from schema_version where version = 2");
        }

        var ticketsBefore = await Count("tickets");
        Assert.Equal(new[] { 2 }, await SchemaMigrator.MigrateAsync(_db));

        Assert.Equal(ticketsBefore, await Count("tickets"));
        Assert.True(ticketsBefore > 0);
        Assert.Equal(0L, await Count("answer_usage"));

        async Task<long> Count(string table)
        {
            await using var connection = await _db.OpenConnectionAsync();
            return await connection.ExecuteScalarAsync<long>($"select count(*) from {table}");
        }
    }

    [Fact]
    public async Task CancelAbandoned_closes_only_old_started_rows_and_reports_how_many()
    {
        var old = Start(at: Noon.AddMinutes(-11));
        var recent = Start(at: Noon.AddMinutes(-9));
        await UsageStore.StartAsync(_db, old);
        await UsageStore.StartAsync(_db, recent);

        var first = await UsageStore.CancelAbandonedAsync(_db, Noon.AddMinutes(-10), Noon);
        var second = await UsageStore.CancelAbandonedAsync(_db, Noon.AddMinutes(-10), Noon);

        Assert.Equal((1, 0), (first, second));
        await using var connection = await _db.OpenConnectionAsync();
        var rows = (await connection.QueryAsync("select id, status, completed_at, cost_usd, input_tokens, error_code from answer_usage"))
            .ToDictionary(r => (Guid)r.id);
        Assert.Equal("cancelled", rows[old.Id].status);
        Assert.Equal(Noon, new DateTimeOffset((DateTime)rows[old.Id].completed_at));
        Assert.Equal("abandoned", rows[old.Id].error_code);
        Assert.Null(rows[old.Id].cost_usd);
        Assert.Equal("started", rows[recent.Id].status);
        Assert.Null(rows[recent.Id].completed_at);
    }
}
