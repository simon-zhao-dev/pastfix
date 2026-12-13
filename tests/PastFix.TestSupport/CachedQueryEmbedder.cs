using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>Looks up the stored vector of a test question instead of running a model. Any other query is an error.</summary>
public sealed class CachedQueryEmbedder(IReadOnlyList<EmbeddingCache> questionSets) : IQueryEmbedder
{
    public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken)
    {
        var item = EmbeddingItem.ForQuery(text);
        return Task.FromResult(
            questionSets.Select(set => set.FindVector(item)).FirstOrDefault(vector => vector is not null)
            ?? throw new EmbeddingCacheException($"There is no stored vector for the question '{text}'."));
    }
}
