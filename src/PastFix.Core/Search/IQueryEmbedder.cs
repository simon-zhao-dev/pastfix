namespace PastFix.Core.Search;

/// <summary>
/// Turns a search query into a vector. This is all Core needs at query time, so it doesn't depend on any
/// AI package; the implementation lives outside Core.
/// </summary>
public interface IQueryEmbedder
{
    /// <summary>
    /// Throws <see cref="SearchUnavailableException"/> when the embedding service fails. The caller's own
    /// cancellation comes through as <see cref="OperationCanceledException"/>, not as a failure.
    /// </summary>
    Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken);
}
