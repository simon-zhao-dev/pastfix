namespace PastFix.Core.Search;

/// <summary>What hybrid search needs: something to embed queries with, and the model the vectors come from.</summary>
public sealed record HybridSearchOptions(IQueryEmbedder Embedder, EmbeddingModel Model)
{
    /// <summary>
    /// The exact version of the running model, compared with the one the stored vectors were made with.
    /// Null when no model is running, as in CI, which skips that check.
    /// </summary>
    public string? ModelDigest { get; init; }

    /// <summary>The RRF constant. Higher values flatten the difference between ranks; 60 is the usual choice.</summary>
    public int RrfK { get; init; } = 60;

    /// <summary>Ignores the keyword ranking. For comparing methods in the evaluation, not a server setting.</summary>
    public bool EmbeddingsOnly { get; init; }
}
