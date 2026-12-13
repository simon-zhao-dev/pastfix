using Dapper;
using Npgsql;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// Client isolation in the database: reads filter on the client, the schema rejects rows that point at another
/// client's data, and vectors are checked against their own client's rows when loaded.
/// </summary>
public class StorageIsolationTests(LoadedDatabase demo) : IClassFixture<LoadedDatabase>
{
    // Made-up clients whose vectors are chosen to expose a leak if there is one.

    [Fact]
    public async Task Database_never_returns_a_near_perfect_match_from_another_client()
    {
        // Client B matches the query perfectly, by words and by vector. Client A is as far away as possible.
        using var data = new TempDataFolder()
            .AddClient("client-a", "Unrelated text.", ("A-1", "Something else"), ("A-2", "Another thing"))
            .AddClient("client-b", "Outdated blueprints.", ("B-1", "Outdated blueprints"), ("B-2", "Outdated blueprints"))
            .Embed("client-a", -1, 0)
            .Embed("client-b", 1, 0);
        var kb = await LoadHybrid(data, new FakeEmbedder(1, 0));

        var tickets = await kb.FindSimilarTicketsAsync("client-a", "outdated blueprints", KnowledgeBase.MaxResultsLimit);
        var runbooks = await kb.SearchRunbooksAsync("client-a", "outdated blueprints", KnowledgeBase.MaxResultsLimit);

        Assert.Equal(new[] { "A-1", "A-2" }, tickets.Select(h => h.TicketId).Order());
        Assert.Equal(new[] { "client-a-runbook" }, runbooks.Select(h => h.RunbookId));
    }

    [Fact]
    public async Task Identical_text_in_two_clients_stays_separate_in_the_database()
    {
        using var data = new TempDataFolder()
            .AddClient("client-a", "Same text.", ("A-1", "Printer offline"))
            .AddClient("client-b", "Same text.", ("B-1", "Printer offline"))
            .Embed("client-a", 1, 0)
            .Embed("client-b", 1, 0);
        var (kb, dataSource) = await LoadHybridWithSource(data, new FakeEmbedder(1, 0));

        // One hash, two rows: one per client.
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            var ticketRows = (await connection.QueryAsync<string>(
                "select client_id from embeddings where item_id like 'ticket:%' order by client_id")).ToList();
            Assert.Equal(new[] { "client-a", "client-b" }, ticketRows);
            Assert.Equal(1L, await connection.ExecuteScalarAsync<long>(
                "select count(distinct text_hash) from embeddings where item_id like 'ticket:%'"));
        }

        Assert.Equal("A-1", Assert.Single(await kb.FindSimilarTicketsAsync("client-a", "printer offline")).TicketId);
        Assert.Equal("B-1", Assert.Single(await kb.FindSimilarTicketsAsync("client-b", "printer offline")).TicketId);
        Assert.Equal("client-a-runbook", Assert.Single(await kb.SearchRunbooksAsync("client-a", "same text")).RunbookId);
        Assert.Equal("client-b-runbook", Assert.Single(await kb.SearchRunbooksAsync("client-b", "same text")).RunbookId);
    }

    [Fact]
    public async Task A_section_cannot_reference_another_clients_runbook()
    {
        await using var dataSource = await TwoClients();
        await using var connection = await dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "insert into runbooks (client_id, id, title, tags, relative_path, position) values ('client-b', 'b-runbook', 'B', '{}', 'b.md', 0)");

        var ex = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(
            "insert into runbook_sections (client_id, runbook_id, position, heading, slug, body) values ('client-a', 'b-runbook', 0, 'H', 'h', 'Body')"));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ex.SqlState);
    }

    [Fact]
    public async Task A_vector_cannot_join_another_clients_embedding_set()
    {
        await using var dataSource = await TwoClients();
        await using var connection = await dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "insert into embedding_sets (client_id, model, dimensions, prefix) values ('client-b', 'test-model', 2, '')");

        var ex = await Assert.ThrowsAsync<PostgresException>(() => connection.ExecuteAsync(
            "insert into embeddings (client_id, model, text_hash, item_id, embedding) values ('client-a', 'test-model', @hash, 'ticket:A-1', '[1,0]')",
            new { hash = new string('0', 64) }));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, ex.SqlState);
    }

    [Fact]
    public async Task Vectors_that_do_not_match_a_clients_rows_stop_loading()
    {
        using var data = new TempDataFolder()
            .AddClient("client-a", "Text of A.", ("A-1", "Printer offline"))
            .Embed("client-a", 1, 0);
        var (_, dataSource) = await LoadHybridWithSource(data, new FakeEmbedder(1, 0));
        await using (var connection = await dataSource.OpenConnectionAsync())
        {
            // Changed in the database without re-embedding.
            await connection.ExecuteAsync("update tickets set title = 'Printer on fire' where client_id = 'client-a' and ticket_id = 'A-1'");
        }

        var rows = await KnowledgeStore.ReadAsync(dataSource, TempDataFolder.Model);
        var ex = Assert.Throws<EmbeddingCacheException>(() => KnowledgeBase.Build(rows, Hybrid(new FakeEmbedder(1, 0))));

        Assert.Contains("ticket:A-1", ex.Message);
        Assert.Contains("client 'client-a'", ex.Message);
        Assert.Contains(Database.LoadCommand, ex.Message);
    }

    // The demo data and its real vectors, read back from the database.

    public static TheoryData<string> AllClients() => new(TestData.KnowledgeBase.Clients.Select(c => c.Id));

    [Theory]
    [MemberData(nameof(AllClients))]
    public async Task Every_golden_question_stays_inside_every_client_from_the_database(string clientId)
    {
        var model = EmbeddingModels.Qwen3Embedding8B;
        var questions = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();
        var kb = KnowledgeBase.Build(
            await KnowledgeStore.ReadAsync(demo.DataSource, model.Model),
            new HybridSearchOptions(new CachedQueryEmbedder(questions), model.Model));
        var client = kb.GetClient(clientId);

        // Every question set, including questions meant for other clients.
        foreach (var question in QuestionFiles.All.SelectMany(QuestionFiles.Texts))
        {
            var runbooks = await kb.SearchRunbooksAsync(clientId, question, KnowledgeBase.MaxResultsLimit);
            Assert.NotEmpty(runbooks);
            Assert.All(runbooks, hit =>
            {
                Assert.StartsWith($"clients/{clientId}/", hit.Path);
                Assert.True(client.Runbooks.ContainsKey(hit.RunbookId), $"{hit.RunbookId} is not {clientId}'s runbook");
            });

            var tickets = await kb.FindSimilarTicketsAsync(clientId, question, KnowledgeBase.MaxResultsLimit);
            Assert.NotEmpty(tickets);
            Assert.All(tickets, hit => Assert.Contains(client.Tickets, t => t.TicketId == hit.TicketId));
        }
    }

    private static HybridSearchOptions Hybrid(IQueryEmbedder embedder) =>
        new(embedder, TempDataFolder.Model) { ModelDigest = TempDataFolder.ModelDigest };

    private static async Task<KnowledgeBase> LoadHybrid(TempDataFolder data, IQueryEmbedder embedder) =>
        (await LoadHybridWithSource(data, embedder)).Kb;

    private static async Task<(KnowledgeBase Kb, NpgsqlDataSource DataSource)> LoadHybridWithSource(TempDataFolder data, IQueryEmbedder embedder)
    {
        var dataSource = await PostgresDatabase.CreateAsync();
        await DataLoader.ReplaceAllAsync(dataSource, DataLoader.ReadDataFolder(data.Root, [TempDataFolder.Measured]));
        return (KnowledgeBase.Build(await KnowledgeStore.ReadAsync(dataSource, TempDataFolder.Model), Hybrid(embedder)), dataSource);
    }

    private static async Task<NpgsqlDataSource> TwoClients()
    {
        var dataSource = await PostgresDatabase.CreateAsync();
        await using var connection = await dataSource.OpenConnectionAsync();
        await connection.ExecuteAsync(
            "insert into clients (id, name, position) values ('client-a', 'A', 0), ('client-b', 'B', 1)");
        return dataSource;
    }
}
