namespace PastFix.Core.Search;

/// <summary>
/// Keyword and embedding search over one client's items, merged with <see cref="ReciprocalRankFusion"/>.
/// Ties go to the better embedding rank, then to the lower item ID.
/// </summary>
public sealed class HybridIndex<T> : ISearchIndex<T>
{
    private readonly HybridSearchOptions _options;
    private readonly Func<T, float[]> _vectorOf;
    private readonly Func<T, string> _idOf;

    // Both indexes refer to items by their position in this list.
    private readonly List<T> _items = [];
    private readonly Bm25Index<int> _keywords = new();
    private readonly VectorIndex _vectors;

    public HybridIndex(HybridSearchOptions options, Func<T, float[]> vectorOf, Func<T, string> idOf)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.RrfK);
        _options = options;
        _vectorOf = vectorOf;
        _idOf = idOf;
        _vectors = new VectorIndex(options.Model.Dimensions);
    }

    public int Count => _items.Count;

    /// <summary><paramref name="text"/> is for keyword search only; the vector comes from the item itself.</summary>
    public void Add(T item, string text)
    {
        _vectors.Add(_idOf(item), _vectorOf(item));
        _keywords.Add(_items.Count, text);
        _items.Add(item);
    }

    public async Task<IReadOnlyList<(T Item, double Score)>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query) || _items.Count == 0 || maxResults <= 0)
        {
            return [];
        }

        var keywordRanking = _options.EmbeddingsOnly ? [] : RankByKeywords(query);
        var embeddingRanking = _vectors.Rank(await _options.Embedder.EmbedQueryAsync(query, cancellationToken));

        // RRF scores are small and close together, so they need more decimals than BM25 scores.
        return ReciprocalRankFusion.Fuse(keywordRanking, embeddingRanking, _options.RrfK)
            .Take(maxResults)
            .Select(r => (_items[r.Position], Math.Round(r.Score, 6)))
            .ToList();
    }

    // Equal BM25 scores are ordered by ID here too; otherwise the order items were added in would affect the result.
    private List<int> RankByKeywords(string query) =>
        _keywords.Search(query, _items.Count)
            .OrderByDescending(r => r.Score)
            .ThenBy(r => _idOf(_items[r.Item]), StringComparer.Ordinal)
            .Select(r => r.Item)
            .ToList();
}
