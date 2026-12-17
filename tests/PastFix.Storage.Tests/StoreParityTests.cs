using System.Text.Json;
using Dapper;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// The knowledge base read from Postgres ranks exactly like the one read from files: the same code over the same rows
/// in the same order. This is the proof that moving storage changed nothing.
/// </summary>
public class StoreParityTests(LoadedDatabase db) : IClassFixture<LoadedDatabase>
{
    public static TheoryData<string> Models() => new(EmbeddingModels.Measured.Select(m => m.Slug));

    [Fact]
    public async Task Keyword_rankings_from_postgres_match_the_snapshot()
    {
        var kb = KnowledgeBase.Build(await KnowledgeStore.ReadAsync(db.DataSource, model: null));

        var actual = KeywordRankings.Rank(kb);

        Assert.Equal(59, actual.Count);
        Assert.True(KeywordRankings.SameRankings(KeywordRankings.ReadSnapshot(), actual));
    }

    [Theory]
    [MemberData(nameof(Models))]
    public async Task Hybrid_and_embeddings_only_from_postgres_match_the_file_library(string slug)
    {
        var model = EmbeddingModels.Measured.Single(m => m.Slug == slug);
        var rows = await KnowledgeStore.ReadAsync(db.DataSource, model.Model);
        var questions = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();

        foreach (var embeddingsOnly in new[] { false, true })
        {
            var fromDatabase = KnowledgeBase.Build(
                rows, new HybridSearchOptions(new StoredQueryEmbedder(questions), model.Model) { EmbeddingsOnly = embeddingsOnly });
            var fromFiles = embeddingsOnly ? TestData.EmbeddingsOnlyWith(model) : TestData.HybridWith(model);

            // Top 20 IDs and scores for all 59 questions.
            var expected = KeywordRankings.Rank(fromFiles);
            Assert.Equal(59, expected.Count);
            Assert.True(
                KeywordRankings.SameRankings(expected, KeywordRankings.Rank(fromDatabase)),
                $"{slug} {(embeddingsOnly ? "embeddings only" : "hybrid")} ranks differently from Postgres");
        }
    }

    [Fact]
    public async Task Positions_survive_the_round_trip()
    {
        var fromFiles = DataFiles.Read(LoadedDatabase.DataRoot, vectorsOf: null);

        var fromDatabase = await KnowledgeStore.ReadAsync(db.DataSource, model: null);

        // Serialized, so that every list is compared by content and in order: clients, runbooks, sections, tickets.
        Assert.Equal(Serialize(fromFiles), Serialize(fromDatabase));
    }

    [Fact]
    public async Task Load_twice_gives_the_same_rows()
    {
        var before = await Snapshot();

        await DataLoader.ReplaceAllAsync(db.DataSource, DataLoader.ReadDataFolder(LoadedDatabase.DataRoot));

        Assert.Equal(before, await Snapshot());
        Assert.Equal(5, before.Clients);
        Assert.Equal(3 * 169, before.Embeddings);
    }

    [Fact]
    public async Task Every_load_records_a_new_load_id_with_the_data_digest()
    {
        var clients = DataLoader.ReadDataFolder(LoadedDatabase.DataRoot);

        var first = await DataLoader.ReplaceAllAsync(db.DataSource, clients);
        var second = await DataLoader.ReplaceAllAsync(db.DataSource, clients);

        Assert.NotEqual(first.LoadId, second.LoadId);
        Assert.Matches("^[0-9a-f]{64}$", first.DataSha256);
        Assert.Equal(first.DataSha256, second.DataSha256); // same data, same digest
        await using var connection = await db.DataSource.OpenConnectionAsync();
        var newest = await connection.QuerySingleAsync<(Guid LoadId, string DataSha256)>(
            "select load_id, data_sha256 from data_loads order by loaded_at desc limit 1");
        Assert.Equal((second.LoadId, second.DataSha256), newest);

        // Different data, different digest.
        var fewer = await DataLoader.ReplaceAllAsync(db.DataSource, clients.Take(4).ToList());
        Assert.NotEqual(first.DataSha256, fewer.DataSha256);
        await DataLoader.ReplaceAllAsync(db.DataSource, clients);
    }

    [Fact]
    public async Task Every_committed_model_is_stored_for_every_client()
    {
        await using var connection = await db.DataSource.OpenConnectionAsync();
        var sets = (await connection.QueryAsync<(string Client, string Model)>(
            "select client_id, model from embedding_sets order by client_id, model")).ToList();

        Assert.Equal(5 * EmbeddingModels.Measured.Count, sets.Count);
        Assert.Equal(EmbeddingModels.Measured.Select(m => m.Model.Name).Order(StringComparer.Ordinal), sets.Select(s => s.Model).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Migrating_again_changes_nothing()
    {
        Assert.Empty(await SchemaMigrator.MigrateAsync(db.DataSource));
    }

    [Fact]
    public void Tests_use_the_same_image_as_docker_compose()
    {
        var compose = File.ReadAllText(Path.Combine(Path.GetDirectoryName(LoadedDatabase.DataRoot)!, "docker-compose.yml"));

        Assert.Contains($"image: {PostgresDatabase.Image}", compose);
    }

    private static string Serialize(IReadOnlyList<ClientData> clients) =>
        JsonSerializer.Serialize(clients.Select(c => new { c.Info, c.Runbooks, c.Tickets }));

    private async Task<(long Clients, long Runbooks, long Sections, long Tickets, long Embeddings, string Digest)> Snapshot()
    {
        await using var connection = await db.DataSource.OpenConnectionAsync();
        return await connection.QuerySingleAsync<(long, long, long, long, long, string)>(
            """
            select (select count(*) from clients), (select count(*) from runbooks), (select count(*) from runbook_sections),
                   (select count(*) from tickets), (select count(*) from embeddings),
                   md5((select string_agg(client_id || model || text_hash || item_id || embedding::text, ',' order by client_id, model, text_hash) from embeddings)
                       || (select string_agg(t::text, ',' order by client_id, position) from tickets t)
                       || (select string_agg(s::text, ',' order by client_id, runbook_id, position) from runbook_sections s))
            """);
    }
}
