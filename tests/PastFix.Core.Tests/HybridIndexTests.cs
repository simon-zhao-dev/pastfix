using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>Vector ranking, rank fusion and the tie-break rule, with vectors small enough to check by hand.</summary>
public class HybridIndexTests
{
    private static readonly EmbeddingModel TwoDimensions = new("test-model", 2, "", "");

    private sealed record Doc(string Id, string Text, float[] Vector);

    private static HybridIndex<Doc> Index(IQueryEmbedder embedder, IEnumerable<Doc> docs, bool embeddingsOnly = false)
    {
        var options = new HybridSearchOptions(embedder, TwoDimensions) { EmbeddingsOnly = embeddingsOnly };
        var index = new HybridIndex<Doc>(options, d => d.Vector, d => d.Id);
        foreach (var doc in docs)
        {
            index.Add(doc, doc.Text);
        }

        return index;
    }

    private static string[] Ids(IEnumerable<(Doc Item, double Score)> results) =>
        results.Select(r => r.Item.Id).ToArray();

    [Fact]
    public void Vectors_are_ranked_by_direction_not_length()
    {
        var index = new VectorIndex(dimensions: 2);
        index.Add("long-but-off", [30, 40]);  // cosine 0.6
        index.Add("short-and-close", [0.4f, 0.3f]); // cosine 0.8
        index.Add("opposite", [-1, 0]); // cosine -1

        Assert.Equal(new[] { 1, 0, 2 }, index.Rank([1, 0]));
    }

    [Fact]
    public void Equally_similar_vectors_are_ranked_by_id()
    {
        var index = new VectorIndex(dimensions: 2);
        index.Add("ticket:C", [1, 0]);
        index.Add("ticket:A", [1, 0]);
        index.Add("ticket:B", [1, 0]);

        Assert.Equal(new[] { 1, 2, 0 }, index.Rank([1, 0]));
    }

    [Fact]
    public void Vectors_that_cannot_be_compared_are_rejected()
    {
        var index = new VectorIndex(dimensions: 2);

        Assert.Throws<ArgumentException>(() => index.Add("too-long", [1, 0, 0]));
        Assert.Throws<ArgumentException>(() => index.Add("no-direction", [0, 0]));
        Assert.Throws<ArgumentException>(() => index.Add("not-a-number", [float.NaN, 1]));
        Assert.Throws<ArgumentException>(() => index.Rank([1, 0, 0]));
    }

    [Fact]
    public void Fusion_adds_one_over_k_plus_rank_from_each_ranking()
    {
        // Keyword: 0, 1. Embedding: 1, 2, 0. Document 2 is found only by the embedding ranking.
        var fused = ReciprocalRankFusion.Fuse([0, 1], [1, 2, 0], k: 60);

        Assert.Equal(new[] { 1, 0, 2 }, fused.Select(f => f.Position));
        Assert.Equal(1.0 / 62 + 1.0 / 61, fused[0].Score, precision: 12);
        Assert.Equal(1.0 / 61 + 1.0 / 63, fused[1].Score, precision: 12);
        Assert.Equal(1.0 / 62, fused[2].Score, precision: 12);
    }

    [Fact]
    public void Fusion_breaks_ties_by_the_better_embedding_rank()
    {
        // The two rankings swap documents 0 and 1, so both score 1/61 + 1/62.
        var fused = ReciprocalRankFusion.Fuse([0, 1], [1, 0], k: 60);

        Assert.Equal(fused[0].Score, fused[1].Score);
        Assert.Equal(new[] { 1, 0 }, fused.Select(f => f.Position));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Search_breaks_a_swap_in_favor_of_the_better_embedding_rank(bool reverse)
    {
        Doc keywordWinner = new("ticket:A", "printer offline", [0.6f, 0.8f]);
        Doc embeddingWinner = new("ticket:B", "printer jam", [1, 0]);
        Doc[] docs = reverse ? [embeddingWinner, keywordWinner] : [keywordWinner, embeddingWinner];

        var results = Index(new FakeEmbedder(1, 0), docs).Search("printer offline", 5);

        Assert.Equal(new[] { "ticket:B", "ticket:A" }, Ids(results));
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("CBA")]
    [InlineData("BCA")]
    public void Identical_documents_come_back_in_id_order_whatever_order_they_were_added(string order)
    {
        var docs = order.Select(c => new Doc($"ticket:{c}", "printer offline", [1, 0]));

        var results = Index(new FakeEmbedder(1, 0), docs).Search("printer", 5);

        Assert.Equal(new[] { "ticket:A", "ticket:B", "ticket:C" }, Ids(results));
    }

    [Fact]
    public void Documents_without_a_shared_word_are_still_found()
    {
        Doc[] docs =
        [
            new("ticket:A", "tablet cracked", [0, 1]),
            new("ticket:B", "old drawings", [1, 0])
        ];

        var results = Index(new FakeEmbedder(1, 0), docs).Search("outdated blueprints", 5);

        Assert.Equal(new[] { "ticket:B", "ticket:A" }, Ids(results));
        Assert.All(results, r => Assert.True(r.Score > 0));
    }

    [Fact]
    public void Embeddings_only_ignores_the_keyword_ranking()
    {
        Doc[] docs =
        [
            new("ticket:A", "printer offline", [0, 1]),
            new("ticket:B", "printer", [0.6f, 0.8f]),
            new("ticket:C", "something else", [1, 0])
        ];
        var embedder = new FakeEmbedder(1, 0);

        Assert.Equal(
            new[] { "ticket:C", "ticket:B", "ticket:A" },
            Ids(Index(embedder, docs, embeddingsOnly: true).Search("printer offline", 5)));

        // With fusion, A's ranks (1 and 3) narrowly beat B's (2 and 2): 1/61 + 1/63 > 1/62 + 1/62.
        Assert.Equal(
            new[] { "ticket:A", "ticket:B", "ticket:C" },
            Ids(Index(embedder, docs).Search("printer offline", 5)));
    }

    [Fact]
    public void Results_are_limited_and_scores_stay_distinguishable()
    {
        // Ranks 1, 2 and 3 in both rankings: RRF scores differ only in the fourth decimal.
        Doc[] docs =
        [
            new("ticket:A", "printer offline again", [1, 0]),
            new("ticket:B", "printer offline", [0.8f, 0.6f]),
            new("ticket:C", "printer", [0.6f, 0.8f]),
            new("ticket:D", "unrelated", [0, 1])
        ];

        var results = Index(new FakeEmbedder(1, 0), docs).Search("printer offline again", 3);

        Assert.Equal(new[] { "ticket:A", "ticket:B", "ticket:C" }, Ids(results));
        Assert.Equal(3, results.Select(r => r.Score).Distinct().Count());
    }

    [Theory]
    [InlineData("", 5)]
    [InlineData("   ", 5)]
    [InlineData("printer", 0)]
    public void Nothing_to_search_for_returns_nothing_and_embeds_nothing(string query, int maxResults)
    {
        var embedder = new FakeEmbedder(1, 0);
        var index = Index(embedder, [new Doc("ticket:A", "printer", [1, 0])]);

        Assert.Empty(index.Search(query, maxResults));
        Assert.Empty(embedder.Queries);
    }

    [Fact]
    public void An_empty_index_returns_nothing_and_embeds_nothing()
    {
        var embedder = new FakeEmbedder(1, 0);

        Assert.Empty(Index(embedder, []).Search("printer", 5));
        Assert.Empty(embedder.Queries);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void The_rrf_constant_must_be_positive(int k)
    {
        var options = new HybridSearchOptions(new FakeEmbedder(1, 0), TwoDimensions) { RrfK = k };

        Assert.Throws<ArgumentOutOfRangeException>(() => new HybridIndex<Doc>(options, d => d.Vector, d => d.Id));
    }
}
