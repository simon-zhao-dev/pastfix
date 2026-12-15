using PastFix.Core;

namespace PastFix.Api;

/// <summary>How the API searches. Keyword needs nothing else; hybrid needs the OpenRouter key and model.</summary>
public enum SearchMode
{
    Keyword,
    Hybrid
}

/// <summary>The "Search" settings section.</summary>
public sealed class SearchOptions
{
    public const string SectionName = "Search";

    /// <summary>Search:Mode, "keyword" (the default) or "hybrid".</summary>
    public SearchMode Mode { get; set; } = SearchMode.Keyword;

    /// <summary>Reads the section, failing on a mode that isn't one of the two, rather than quietly using keyword.</summary>
    public static SearchOptions From(IConfiguration configuration)
    {
        var mode = configuration[$"{SectionName}:Mode"];
        if (string.IsNullOrWhiteSpace(mode))
        {
            return new SearchOptions();
        }

        return Enum.TryParse<SearchMode>(mode, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? new SearchOptions { Mode = parsed }
            : throw new InvalidOperationException($"Search:Mode is '{mode}'. Use 'keyword' or 'hybrid'.");
    }
}

/// <summary>
/// The knowledge bases the API serves, by search mode. A keyword one always exists; a hybrid one only when
/// Search:Mode is hybrid, so a keyword request never depends on the embedding service.
/// </summary>
public sealed class SearchModes(SearchMode defaultMode, KnowledgeBase keyword, KnowledgeBase? hybrid)
{
    /// <summary>What a request without a mode uses: Search:Mode.</summary>
    public SearchMode Default { get; } = defaultMode;

    public IReadOnlyList<SearchMode> Available { get; } =
        hybrid is null ? [SearchMode.Keyword] : [SearchMode.Keyword, SearchMode.Hybrid];

    /// <summary>
    /// The knowledge base for a request's mode (null means the default). Hybrid on a keyword-only server is a
    /// client error, never a quiet fall back to keyword.
    /// </summary>
    public KnowledgeBase For(SearchMode? requested) => (requested ?? Default) switch
    {
        SearchMode.Keyword => keyword,
        SearchMode.Hybrid => hybrid ?? throw new ClientAccessException("Hybrid search is not enabled on this server."),
        var other => throw new ArgumentOutOfRangeException(nameof(requested), other, null)
    };
}

/// <summary>What the API is serving, for /api/health: the search mode and, in hybrid mode, the embedding model.</summary>
public sealed record SearchStatus(SearchMode Mode, string? EmbeddingModel);
