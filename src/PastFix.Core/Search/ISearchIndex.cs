namespace PastFix.Core.Search;

/// <summary>
/// A search index over one client's items. <see cref="Bm25Index{T}"/> searches by keywords;
/// <see cref="HybridIndex{T}"/> adds embeddings.
/// </summary>
public interface ISearchIndex<T>
{
    int Count { get; }

    void Add(T item, string text);

    /// <summary>
    /// Best matches first. Only items with a positive score are returned. Scores only compare results within one
    /// search: their scale depends on the implementation.
    /// </summary>
    IReadOnlyList<(T Item, double Score)> Search(string query, int maxResults);
}
