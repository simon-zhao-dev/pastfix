using System.Text.Json;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>
/// Every question set (golden-questions*.json) and its stored vectors (golden-questions*.embeddings.jsonl).
/// Each set keeps its own file, so adding a set never touches another one.
/// </summary>
public static class QuestionFiles
{
    private static readonly EmbeddingModel Model = EmbeddingModel.NomicEmbedText;

    public static IReadOnlyList<string> All =>
        Directory.GetFiles(AppContext.BaseDirectory, "golden-questions*.json").Order(StringComparer.Ordinal).ToList();

    public static string EmbeddingsPathFor(string questionsPath) =>
        Path.ChangeExtension(questionsPath, ".embeddings.jsonl");

    /// <summary>The stored vectors of one set, checked against its questions.</summary>
    public static EmbeddingCache LoadEmbeddings(string questionsPath) =>
        EmbeddingCache.Load(
            EmbeddingsPathFor(questionsPath),
            EmbeddingCacheHeader.ForQueries(Model, digest: null),
            Texts(questionsPath).Select(EmbeddingItem.ForQuery).ToList());

    /// <summary>The question texts of one set, without its labels, which differ between sets.</summary>
    public static List<string> Texts(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray().Select(q => q.GetProperty("question").GetString()!).ToList();
    }
}
