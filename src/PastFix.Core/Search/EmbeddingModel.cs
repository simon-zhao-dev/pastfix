namespace PastFix.Core.Search;

/// <summary>
/// An embedding model and how to use it. Vectors from different models can't be compared, so documents and
/// queries must use the same one. Some models expect a prefix that says which of the two a text is.
/// </summary>
public sealed record EmbeddingModel(string Name, int Dimensions, string DocumentPrefix, string QueryPrefix)
{
    public static readonly EmbeddingModel NomicEmbedText =
        new("nomic-embed-text:v1.5", 768, "search_document: ", "search_query: ");
}
