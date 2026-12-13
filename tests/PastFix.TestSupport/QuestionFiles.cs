using PastFix.Core;
using System.Text.Json;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>
/// Every question set (golden-questions*.json) and its stored vectors for each model, in
/// embeddings/&lt;model slug&gt;/golden-questions*.embeddings.jsonl.
/// Each set keeps its own file, so adding a set never touches another one.
/// </summary>
public static class QuestionFiles
{
    /// <summary>The folder in the repo that holds the question sets, found the same way as the data folder.</summary>
    public static string Folder =>
        Path.Combine(Path.GetDirectoryName(DataFolder.Resolve(null))!, "tests", "PastFix.Core.Tests");

    public static IReadOnlyList<string> All =>
        Directory.GetFiles(Folder, "golden-questions*.json").Order(StringComparer.Ordinal).ToList();

    public static string EmbeddingsPathFor(string questionsPath, MeasuredModel model) =>
        EmbeddingPaths.ForQuestions(questionsPath, model);

    /// <summary>The stored vectors of one set, checked against its questions.</summary>
    public static EmbeddingCache LoadEmbeddings(string questionsPath, MeasuredModel model) =>
        EmbeddingCache.Load(
            EmbeddingsPathFor(questionsPath, model),
            EmbeddingCacheHeader.ForQueries(model.Model, digest: null),
            Texts(questionsPath).Select(EmbeddingItem.ForQuery).ToList(),
            DataFiles.RebuildCommand(model));

    /// <summary>The question texts of one set, without its labels, which differ between sets.</summary>
    public static List<string> Texts(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray().Select(q => q.GetProperty("question").GetString()!).ToList();
    }
}
