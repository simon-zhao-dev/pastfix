using PastFix.Core.Search;

namespace PastFix.Core.Loading;

/// <summary>
/// Where each model's stored vectors live, so several models can sit side by side:
/// data/clients/&lt;client&gt;/embeddings/&lt;model slug&gt;.jsonl for documents, and
/// &lt;question folder&gt;/embeddings/&lt;model slug&gt;/&lt;set&gt;.embeddings.jsonl for each golden-question set.
/// </summary>
public static class EmbeddingPaths
{
    public const string FolderName = "embeddings";

    public static string ForClient(string clientFolder, MeasuredModel model) =>
        Path.Combine(clientFolder, FolderName, $"{model.Slug}.jsonl");

    public static string ForQuestions(string questionsPath, MeasuredModel model) =>
        Path.Combine(
            Path.GetDirectoryName(questionsPath)!,
            FolderName,
            model.Slug,
            $"{Path.GetFileNameWithoutExtension(questionsPath)}.embeddings.jsonl");
}
