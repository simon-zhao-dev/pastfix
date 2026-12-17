using Dapper;
using Npgsql;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>A loaded database, and a PgBouncer in transaction mode in front of it (as Neon's pooled endpoint is).</summary>
public sealed class PooledDatabase : IAsyncLifetime
{
    private readonly LoadedDatabase _direct = new();
    private PgBouncer _pooler = null!;

    public NpgsqlDataSource DirectOwner => _direct.DataSource;

    public NpgsqlDataSource DirectApp => _direct.AppDataSource;

    /// <summary>The owner through the pooler, as the load must never be run.</summary>
    public NpgsqlDataSource PooledOwner { get; private set; } = null!;

    /// <summary>The API's login through the pooler, with the settings of <c>Database:Pooler</c>.</summary>
    public NpgsqlDataSource PooledApp { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _direct.InitializeAsync();
        _pooler = await PgBouncer.StartAsync(_direct.Logins);
        PooledOwner = Database.CreateDataSource(_pooler.Logins.Owner, pooler: true);
        PooledApp = Database.CreateDataSource(_pooler.Logins.App, pooler: true);
    }

    public async Task DisposeAsync()
    {
        await PooledOwner.DisposeAsync();
        await PooledApp.DisposeAsync();
        await _pooler.DisposeAsync();
        await _direct.DisposeAsync();
    }
}

/// <summary>
/// Row-level security and the knowledge read through PgBouncer in transaction mode: the client setting is
/// <c>set_config(..., true)</c>, local to a transaction, so it must neither leak to the next client of the same server
/// connection nor be lost between statements of one transaction.
/// </summary>
public class PgBouncerTests(PooledDatabase db) : IClassFixture<PooledDatabase>
{
    [Fact]
    public async Task Set_config_true_survives_a_pgbouncer_transaction_pool()
    {
        var clients = new[] { "dental-clinic", "law-office", "accounting-firm", "dental-clinic", "law-office" };
        var directTickets = new Dictionary<string, long>();
        await using (var direct = await db.DirectOwner.OpenConnectionAsync())
        {
            foreach (var id in clients.Distinct())
            {
                directTickets[id] = await direct.ExecuteScalarAsync<long>("select count(*) from tickets where client_id = @id", new { id });
            }
        }

        // Many concurrent clients share the pooler's few server connections; each must see only its own rows.
        var rounds = Enumerable.Range(0, 25).SelectMany(_ => clients).ToList();
        var backends = new System.Collections.Concurrent.ConcurrentBag<int>();
        await Parallel.ForEachAsync(rounds, new ParallelOptions { MaxDegreeOfParallelism = 5 }, async (clientId, ct) =>
        {
            await using var connection = await db.PooledApp.OpenConnectionAsync(ct);
            await using var transaction = await Database.BeginClientTransactionAsync(connection, clientId, ct);

            // Several statements: the setting holds for the whole transaction, on one server connection.
            for (var i = 0; i < 3; i++)
            {
                var seen = (await connection.QueryAsync<string>("select distinct client_id from tickets", transaction: transaction)).ToList();
                Assert.Equal([clientId], seen);
            }

            Assert.Equal(directTickets[clientId], await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction));
            backends.Add(await connection.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: transaction));
            await transaction.CommitAsync(ct);
        });

        // The pooler really multiplexed: more transactions than server connections (default_pool_size = 2 per user).
        Assert.True(backends.Distinct().Count() <= 2, $"{backends.Distinct().Count()} server connections served {backends.Count} transactions");

        // After a transaction, the next one on the same server connection starts with no client.
        for (var i = 0; i < 10; i++)
        {
            await using var connection = await db.PooledApp.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Equal(0L, await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction));
            Assert.True(string.IsNullOrEmpty(await connection.ExecuteScalarAsync<string?>(
                "select current_setting('pastfix.client_id', true)", transaction: transaction)));
        }
    }

    [Fact]
    public async Task Rls_tests_hold_through_pgbouncer()
    {
        // The same assertions as RowLevelSecurityTests, with the app login connected through the pooler.
        await RlsAssertions.WithoutAClientEveryClientTableIsEmptyAsync(db.DirectOwner, db.PooledApp);
        await RlsAssertions.WithAClientOnlyThatClientsRowsAreVisibleAsync(db.DirectOwner, db.PooledApp);
        await RlsAssertions.AppRoleCannotWriteAsync(db.PooledApp);
    }

    [Fact]
    public async Task Knowledge_read_through_pgbouncer_ranks_like_direct()
    {
        var direct = KeywordRankings.Rank(KnowledgeBase.Build(await KnowledgeStore.ReadAsync(db.DirectApp, model: null)));
        var pooled = KeywordRankings.Rank(KnowledgeBase.Build(await KnowledgeStore.ReadAsync(db.PooledApp, model: null)));

        Assert.Equal(59, pooled.Count);
        Assert.True(KeywordRankings.SameRankings(direct, pooled));
        Assert.True(KeywordRankings.SameRankings(KeywordRankings.ReadSnapshot(), pooled));
    }

    [Fact]
    public async Task Load_refuses_a_pooled_connection_string()
    {
        var clients = PastFix.Storage.DataLoader.ReadDataFolder(LoadedDatabase.DataRoot);

        // Marked by the Database:Pooler setting, whatever the host is called.
        var viaSetting = await Assert.ThrowsAsync<InvalidOperationException>(
            () => DataLoader.MigrateAndLoadAsync(db.PooledOwner, clients, appLogin: null));
        Assert.Contains("direct host", viaSetting.Message);
        Assert.Contains("advisory lock", viaSetting.Message);

        // Recognised by Neon's host name, before any connection is tried (the host doesn't exist).
        await using var neon = Database.CreateDataSource(
            "Host=ep-cool-darkness-123456-pooler.eu-central-1.aws.neon.tech;Database=neondb;Username=owner;Password=x");
        var viaHost = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigrator.MigrateAsync(neon));
        Assert.Contains("direct host", viaHost.Message);

        // The same load through the direct host works, so the refusal is about the pooler and nothing else.
        await DataLoader.MigrateAndLoadAsync(db.DirectOwner, clients, appLogin: null);
    }

    [Fact]
    public void The_pooler_setting_applies_the_neon_pool_values_and_leaves_the_rest()
    {
        var applied = new NpgsqlConnectionStringBuilder(Database.ApplyPoolerSettings(
            "Host=ep-x-pooler.neon.tech;Database=neondb;Username=pastfix_api;Password=x;SSL Mode=VerifyFull;Channel Binding=Require;Maximum Pool Size=50"));

        Assert.True(applied.NoResetOnClose);
        Assert.Equal((5, 15, 30), (applied.MaxPoolSize, applied.Timeout, applied.CommandTimeout));
        Assert.Equal((SslMode.VerifyFull, ChannelBinding.Require, "ep-x-pooler.neon.tech"), (applied.SslMode, applied.ChannelBinding, applied.Host));
    }
}
