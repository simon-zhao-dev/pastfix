using System.Text.Json.Serialization;
using PastFix.Core.Search;

namespace PastFix.Embeddings;

/// <summary>OpenRouter's "provider" object: which hosts may serve a request. Null fields are left out of the request.</summary>
public sealed record ProviderPreferences(
    [property: JsonPropertyName("only")] string[]? Only,
    [property: JsonPropertyName("order")] string[]? Order,
    [property: JsonPropertyName("allow_fallbacks")] bool? AllowFallbacks,
    [property: JsonPropertyName("data_collection")] string DataCollection);

/// <summary>
/// A measured model as OpenRouter serves it. <paramref name="DimensionsToSend"/> is null to leave the model at its
/// native size without asking the provider to shorten it.
/// </summary>
public sealed record OpenRouterModel(MeasuredModel Measured, int? DimensionsToSend, ProviderPreferences Provider)
{
    public EmbeddingModel Model => Measured.Model;
}

/// <summary>
/// Routing for the milestone 1 models, fixed on Dec 13, 2026 before either was run (README, "Hybrid settings for
/// milestone 1"). Pinned by OpenRouterModelsTests.
/// </summary>
public static class OpenRouterModels
{
    public static readonly OpenRouterModel OpenAiTextEmbedding3Small = new(
        EmbeddingModels.OpenAiTextEmbedding3Small,
        DimensionsToSend: 1536,
        new ProviderPreferences(Only: ["openai", "azure"], Order: null, AllowFallbacks: null, DataCollection: "deny"));

    // One host, so stored and live vectors come from the same weights.
    public static readonly OpenRouterModel Qwen3Embedding8B = new(
        EmbeddingModels.Qwen3Embedding8B,
        DimensionsToSend: null,
        new ProviderPreferences(Only: null, Order: ["deepinfra"], AllowFallbacks: false, DataCollection: "deny"));

    public static IReadOnlyList<OpenRouterModel> All { get; } = [OpenAiTextEmbedding3Small, Qwen3Embedding8B];

    /// <summary>The model with this slug. Anything else, including the nomic reference set, is a configuration error.</summary>
    public static OpenRouterModel ForSlug(string slug) =>
        All.FirstOrDefault(m => m.Measured.Slug == slug)
        ?? throw new InvalidOperationException(
            $"'{slug}' is not an OpenRouter embedding model. Use one of: {string.Join(", ", All.Select(m => m.Measured.Slug))}.");
}
