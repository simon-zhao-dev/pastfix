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

/// <summary>What the API is serving, for /api/health: the search mode and, in hybrid mode, the embedding model.</summary>
public sealed record SearchStatus(SearchMode Mode, string? EmbeddingModel);
