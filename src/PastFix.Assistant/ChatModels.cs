using PastFix.Embeddings;

namespace PastFix.Assistant;

/// <summary>
/// A chat model as OpenRouter serves it, with the routing and the prices tied to it. Only the slug comes from
/// configuration (<c>OpenRouter:ChatModel</c>); changing a model is a code change with its own pinned settings.
/// </summary>
public sealed record ChatModel(
    string Name,
    string Slug,
    ProviderPreferences Provider,
    decimal InputPricePerMillion,
    decimal OutputPricePerMillion);

/// <summary>Pinned on Dec 14, 2026, before any real run (see the milestone 2 plan, section 3).</summary>
public static class ChatModels
{
    // DeepInfra's plain fp8 endpoint, no fallbacks: one host and one data policy cover the whole request.
    public static readonly ChatModel MistralSmall32 = new(
        "mistralai/mistral-small-3.2-24b-instruct",
        "mistral-small-3.2-24b-instruct",
        new ProviderPreferences(Only: ["deepinfra/fp8"], Order: null, AllowFallbacks: false, DataCollection: "deny"),
        InputPricePerMillion: 0.075m,
        OutputPricePerMillion: 0.20m);

    public static IReadOnlyList<ChatModel> All { get; } = [MistralSmall32];

    /// <summary>The model with this OpenRouter name (the value of <c>OpenRouter:ChatModel</c>). Anything else is a configuration error.</summary>
    public static ChatModel ForName(string name) =>
        All.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.Ordinal))
        ?? throw new InvalidOperationException(
            $"'{name}' is not a chat model. Set OpenRouter:ChatModel to one of: {string.Join(", ", All.Select(m => m.Name))}.");
}

/// <summary>Thrown when OpenRouter or the model can't deliver an answer: error status, error chunk, bad JSON or a dropped stream.</summary>
public sealed class ChatModelException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>Thrown by <see cref="ChatGateway"/> when the model is too slow, so the caller can report "timeout".</summary>
public sealed class ChatTimeoutException(string message) : Exception(message);
