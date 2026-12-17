using Dapper;
using Npgsql;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// The core of the row-level security tests, as functions of an owner data source and an app-login data source, so
/// the same assertions run directly (<see cref="RowLevelSecurityTests"/>) and through a transaction pooler
/// (<see cref="PgBouncerTests"/>).
/// </summary>
internal static class RlsAssertions
{
    // Every table with a client_id column. The client directory (clients) is the one table readable without one.
    public static readonly string[] ClientTables = ["runbooks", "runbook_sections", "tickets", "embedding_sets", "embeddings", "answer_usage"];

    public static readonly string[] KnowledgeTables = ["clients", "runbooks", "runbook_sections", "tickets", "embedding_sets", "embeddings"];

    public static AnswerUsageStart Start(string clientId, DateTimeOffset at) =>
        new(Guid.NewGuid(), clientId, at, "hybrid", "mistralai/mistral-small-3.2-24b-instruct", 8, true);

    private static readonly DateTimeOffset Noon = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    public static async Task WithoutAClientEveryClientTableIsEmptyAsync(NpgsqlDataSource owner, NpgsqlDataSource app)
    {
        await UsageStore.StartAsync(owner, Start("dental-clinic", Noon));

        foreach (var table in ClientTables)
        {
            Assert.True(await OwnerCount(owner, table, clientId: null) > 0, $"{table} has no rows to hide");

            await using var connection = await app.OpenConnectionAsync();
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>($"select count(*) from {table}"));

            await using var transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync("select set_config('pastfix.client_id', '', true)", transaction: transaction);
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>($"select count(*) from {table}", transaction: transaction));
        }

        // The stated exception: the client directory that GET /api/clients serves.
        await using var directory = await app.OpenConnectionAsync();
        Assert.Equal(5L, await directory.ExecuteScalarAsync<long>("select count(*) from clients"));
    }

    public static async Task WithAClientOnlyThatClientsRowsAreVisibleAsync(NpgsqlDataSource owner, NpgsqlDataSource app)
    {
        await UsageStore.StartAsync(owner, Start("dental-clinic", Noon));
        await UsageStore.StartAsync(owner, Start("law-office", Noon));
        var clients = await OwnerClientIds(owner);
        Assert.Equal(5, clients.Count);

        foreach (var clientId in clients)
        {
            await using var connection = await app.OpenConnectionAsync();
            await using var transaction = await Database.BeginClientTransactionAsync(connection, clientId);
            foreach (var table in ClientTables)
            {
                // No where clause: the policy alone narrows the table to exactly this client's rows.
                var visible = await connection.ExecuteScalarAsync<long>($"select count(*) from {table}", transaction: transaction);
                Assert.Equal(await OwnerCount(owner, table, clientId), visible);
            }

            Assert.True(await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction) > 0);
        }
    }

    public static async Task AppRoleCannotWriteAsync(NpgsqlDataSource app)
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
            await using var connection = await app.OpenConnectionAsync();
            await using var transaction = await Database.BeginClientTransactionAsync(connection, "dental-clinic");
            var error = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(sql, transaction: transaction));
            Assert.True(error.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"{sql}: {error.SqlState} {error.MessageText}");
        }
    }

    private static async Task<long> OwnerCount(NpgsqlDataSource owner, string table, string? clientId)
    {
        await using var connection = await owner.OpenConnectionAsync();
        return await connection.ExecuteScalarAsync<long>(
            $"select count(*) from {table} where @clientId::text is null or client_id = @clientId", new { clientId });
    }

    private static async Task<List<string>> OwnerClientIds(NpgsqlDataSource owner)
    {
        await using var connection = await owner.OpenConnectionAsync();
        return (await connection.QueryAsync<string>("select id from clients order by position")).AsList();
    }
}
