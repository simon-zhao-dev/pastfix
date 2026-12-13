using Microsoft.Extensions.AI;
using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.Embeddings;

/// <summary>
/// Embeds search queries with any <see cref="IEmbeddingGenerator{TInput,TEmbedding}"/>, adding the model's query
/// prefix. Every failure becomes <see cref="SearchUnavailableException"/> (a 503), so hybrid search never quietly
/// falls back to keywords. Only the caller's own cancellation passes through.
/// </summary>
public sealed class EmbeddingGeneratorQueryEmbedder(
    IEmbeddingGenerator<string, Embedding<float>> generator, EmbeddingModel model) : IQueryEmbedder
{
    public const string UnavailableMessage =
        "The embedding service is unavailable, so hybrid search can't run right now. Try again in a moment.";

    public async Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken)
    {
        try
        {
            var embeddings = await generator.GenerateAsync([model.QueryPrefix + text], cancellationToken: cancellationToken);
            var vector = embeddings.Count == 1 ? embeddings[0].Vector.ToArray() : null;
            return vector is not null && vector.Length == model.Dimensions
                ? vector
                : throw new OpenRouterException($"Expected one vector of {model.Dimensions} dimensions.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The details (status, provider message) stay in the inner exception for logs; the message is safe to show.
            throw new SearchUnavailableException(UnavailableMessage, ex);
        }
    }
}
