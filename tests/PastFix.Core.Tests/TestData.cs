using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>Loads the repo's demo data once for all tests, in each search mode.</summary>
public static class TestData
{
    private static readonly Lazy<KnowledgeBase> Keyword =
        new(() => KnowledgeBase.Load(DataFolder.Resolve(null)));

    private static readonly Lazy<KnowledgeBase> HybridInstance = new(() => LoadHybrid(embeddingsOnly: false));

    private static readonly Lazy<KnowledgeBase> EmbeddingsOnlyInstance = new(() => LoadHybrid(embeddingsOnly: true));

    public static KnowledgeBase KnowledgeBase => Keyword.Value;

    /// <summary>Hybrid search. Only test questions can be searched, because their vectors are stored.</summary>
    public static KnowledgeBase Hybrid => HybridInstance.Value;

    /// <summary>Hybrid search without the keyword ranking, to compare the methods.</summary>
    public static KnowledgeBase EmbeddingsOnly => EmbeddingsOnlyInstance.Value;

    private static KnowledgeBase LoadHybrid(bool embeddingsOnly)
    {
        var model = EmbeddingModels.Nomic;
        var questions = QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, model)).ToList();

        return KnowledgeBase.Load(
            DataFolder.Resolve(null),
            new HybridSearchOptions(new CachedQueryEmbedder(questions), model) { EmbeddingsOnly = embeddingsOnly });
    }
}
