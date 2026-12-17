namespace PastFix.Embeddings;

/// <summary>
/// The "OpenRouter" settings section. The key comes from user-secrets locally and from an environment variable
/// elsewhere (on App Service, the app setting OpenRouter__ApiKey), never from appsettings.json.
/// </summary>
public sealed class OpenRouterOptions
{
    public const string SectionName = "OpenRouter";

    public string BaseUrl { get; set; } = "https://openrouter.ai/api/v1";

    public string? ApiKey { get; set; }

    /// <summary>The slug of one of <see cref="OpenRouterModels.All"/>, such as "openai-text-embedding-3-small".</summary>
    public string EmbeddingModel { get; set; } = "";

    /// <summary>OpenRouter's name of the chat model, such as "mistralai/mistral-small-3.2-24b-instruct". It must be one of ChatModels in PastFix.Assistant; empty when answers are off.</summary>
    public string ChatModel { get; set; } = "";

    /// <summary>How long one embedding call may take before search reports the service as unavailable.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);
}
