using System.Collections.Concurrent;
using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>Loads the repo's demo data once for all tests, in each search mode and for each model.</summary>
public static class TestData
{
    private static readonly Lazy<KnowledgeBase> Keyword =
        new(() => KnowledgeBase.Load(DataFolder.Resolve(null)));

    private static readonly ConcurrentDictionary<(string Slug, bool EmbeddingsOnly), Lazy<KnowledgeBase>> Loaded = new();

    public static KnowledgeBase KnowledgeBase => Keyword.Value;

    /// <summary>Hybrid search with the nomic reference vectors. Only test questions can be searched.</summary>
    public static KnowledgeBase Hybrid => HybridWith(EmbeddingModels.Nomic);

    /// <summary>Hybrid search without the keyword ranking, with the nomic reference vectors.</summary>
    public static KnowledgeBase EmbeddingsOnly => EmbeddingsOnlyWith(EmbeddingModels.Nomic);

    /// <summary>Hybrid search with one model's committed vectors. Only test questions can be searched.</summary>
    public static KnowledgeBase HybridWith(MeasuredModel model) => Get(model, embeddingsOnly: false);

    /// <summary>One model's vectors without the keyword ranking, to compare the methods.</summary>
    public static KnowledgeBase EmbeddingsOnlyWith(MeasuredModel model) => Get(model, embeddingsOnly: true);

    private static KnowledgeBase Get(MeasuredModel model, bool embeddingsOnly) =>
        Loaded.GetOrAdd((model.Slug, embeddingsOnly), _ => new(() => Load(model, embeddingsOnly))).Value;

    private static KnowledgeBase Load(MeasuredModel model, bool embeddingsOnly)
    {
        var questions = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();

        // Same settings for every model, fixed before any OpenRouter run: RRF k = 60, no other tuning.
        return KnowledgeBase.Load(
            DataFolder.Resolve(null),
            new HybridSearchOptions(new StoredQueryEmbedder(questions), model) { EmbeddingsOnly = embeddingsOnly });
    }
}
