namespace PastFix.Core.Search;

/// <summary>
/// An embedding model whose search results are measured and published.
/// <paramref name="Slug"/> names the folder or file its vectors are kept in. <paramref name="VersionLabel"/> goes in
/// the cache header's digest field. <paramref name="PricePerMillionTokens"/> is null for a model that runs locally.
/// </summary>
public sealed record MeasuredModel(
    EmbeddingModel Model,
    string Slug,
    string VersionLabel,
    decimal? PricePerMillionTokens);

/// <summary>
/// The models measured in milestone 1. Settings fixed on Dec 13, 2026, before either OpenRouter model was run;
/// see "Hybrid settings for milestone 1" in the README. Don't change them after seeing results.
/// </summary>
public static class EmbeddingModels
{
    /// <summary>msp-runbook-mcp's model, via Ollama. Kept as a reference; it can't serve queries here.</summary>
    public static readonly MeasuredModel Nomic = new(
        EmbeddingModel.NomicEmbedText,
        "nomic-embed-text-v1.5",
        "0a109f422b47e3a30ba2b10eca18548e944e8a23073ee3f3e947efcf3c45e59f",
        PricePerMillionTokens: null);

    /// <summary>OpenAI's guide recommends no prefix for documents or queries. 1536 is the native size.</summary>
    public static readonly MeasuredModel OpenAiTextEmbedding3Small = new(
        new EmbeddingModel("openai/text-embedding-3-small", 1536, DocumentPrefix: "", QueryPrefix: ""),
        "openai-text-embedding-3-small",
        "openai/text-embedding-3-small@2024-01-25",
        PricePerMillionTokens: 0.02m);

    /// <summary>
    /// The query instruction is the model card's, word for word (https://huggingface.co/Qwen/Qwen3-Embedding-8B):
    /// f'Instruct: {task_description}\nQuery:{query}' with the card's web search task. The card says documents need
    /// no instruction. 4096 is the native size.
    /// </summary>
    public static readonly MeasuredModel Qwen3Embedding8B = new(
        new EmbeddingModel(
            "qwen/qwen3-embedding-8b",
            4096,
            DocumentPrefix: "",
            QueryPrefix: "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:"),
        "qwen-qwen3-embedding-8b",
        "qwen/qwen3-embedding-8b@deepinfra",
        PricePerMillionTokens: 0.01m);

    public static IReadOnlyList<MeasuredModel> Measured { get; } = [Nomic, OpenAiTextEmbedding3Small, Qwen3Embedding8B];

    /// <summary>The models the API can use for hybrid search. One of them becomes the default by <see cref="DefaultModelRule"/>.</summary>
    public static IReadOnlyList<MeasuredModel> OpenRouterCandidates { get; } = [OpenAiTextEmbedding3Small, Qwen3Embedding8B];
}
