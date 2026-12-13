namespace PastFix.Core.Search;

/// <summary>
/// Turns a search query into a vector. This is all Core needs at query time, so it doesn't depend on any
/// AI package; the implementation lives outside Core.
/// </summary>
public interface IQueryEmbedder
{
    float[] EmbedQuery(string text);
}
