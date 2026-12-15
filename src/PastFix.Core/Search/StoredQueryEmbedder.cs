using PastFix.Core.Loading;

namespace PastFix.Core.Search;

/// <summary>
/// Looks up the stored vector of a known question instead of running a model, so tests and the answer evaluation can
/// search in hybrid mode without a key or a network. Any other query is an error, never a silent keyword fallback.
/// </summary>
public sealed class StoredQueryEmbedder(IReadOnlyList<EmbeddingCache> questionSets) : IQueryEmbedder
{
    public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken)
    {
        var item = EmbeddingItem.ForQuery(text);
        return Task.FromResult(
            questionSets.Select(set => set.FindVector(item)).FirstOrDefault(vector => vector is not null)
            ?? throw new EmbeddingCacheException($"There is no stored vector for the question '{text}'."));
    }
}
