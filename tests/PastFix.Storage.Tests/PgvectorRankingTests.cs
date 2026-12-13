using Dapper;
using Pgvector;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;
using Xunit.Abstractions;

namespace PastFix.Storage.Tests;

/// <summary>
/// Ranking inside Postgres with pgvector gives the same order as the in-memory <see cref="VectorIndex"/>, for every
/// golden question and every model. Moving vector search into the database later is then a query change. If a
/// near-tie ever differs, record which one; don't loosen the test.
/// </summary>
public class PgvectorRankingTests(LoadedDatabase db, ITestOutputHelper output) : IClassFixture<LoadedDatabase>
{
    public static TheoryData<string> Models() => new(EmbeddingModels.Measured.Select(m => m.Slug));

    [Theory]
    [MemberData(nameof(Models))]
    public async Task Pgvector_ranks_like_VectorIndex_for_every_golden_question(string slug)
    {
        var model = EmbeddingModels.Measured.Single(m => m.Slug == slug);
        var questionVectors = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();
        var files = DataFiles.Read(LoadedDatabase.DataRoot, model);
        await using var connection = await db.DataSource.OpenConnectionAsync();

        var compared = 0;
        foreach (var question in QuestionFiles.All.SelectMany(KeywordRankings.Questions))
        {
            var query = questionVectors.Select(set => set.FindVector(EmbeddingItem.ForQuery(question.Question))).First(v => v is not null)!;
            var client = files.Single(c => c.Info.Id == question.Client);

            // In memory, as the knowledge base does it: every item of the client, in item order.
            var items = ClientPartition.Create(client).EmbeddingItems;
            var index = new VectorIndex(model.Model.Dimensions);
            foreach (var item in items)
            {
                index.Add(item.Id, client.Vectors!.VectorFor(item));
            }

            var inMemory = index.Rank(query).Select(i => items[i].Id).ToList();

            // In Postgres: cosine distance, ties to the lower ID in ordinal order, as VectorIndex breaks them.
            var inDatabase = (await connection.QueryAsync<string>(
                """
                select item_id from embeddings
                where client_id = @client and model = @model
                order by embedding <=> @query, item_id collate "C"
                """,
                new { client = question.Client, model = model.Model.Name, query = new Vector(query) })).ToList();

            Assert.Equal(inMemory.Count, inDatabase.Count);
            Assert.True(inMemory.SequenceEqual(inDatabase), $"{slug}: pgvector orders [{question.Client}] '{question.Question}' differently");
            compared++;
        }

        output.WriteLine($"{slug}: {compared} questions ranked identically by pgvector and VectorIndex");
        Assert.Equal(59, compared);
    }
}
