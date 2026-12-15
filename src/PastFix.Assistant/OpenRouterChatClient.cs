using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using PastFix.Embeddings;

namespace PastFix.Assistant;

/// <summary>
/// Streaming chat from OpenRouter's /chat/completions. A small client of its own, like the embeddings one, because the
/// request carries OpenRouter's "provider" object. Text arrives as updates; the last update carries the usage, the
/// cost OpenRouter charged and the provider that served the request. The generation ID is the update's ResponseId.
/// Timeouts are the gateway's job; this client only honours the caller's token, on the request and on every read.
/// </summary>
public sealed class OpenRouterChatClient : IChatClient
{
    private const int MaxErrorDetailLength = 200;

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly OpenRouterOptions _options;
    private readonly ChatModel _model;
    private readonly AnswerSettings _settings;

    public OpenRouterChatClient(HttpClient http, OpenRouterOptions options, ChatModel model, AnswerSettings settings)
    {
        _http = http;
        _options = options;
        _model = model;
        _settings = settings;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        (await GetStreamingResponseAsync(messages, options, cancellationToken)
            .ToChatResponseAsync(cancellationToken));

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("OpenRouter:ApiKey is not set.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl.TrimEnd('/')}/chat/completions")
        {
            Content = JsonContent.Create(
                new Request(
                    _model.Name,
                    messages.Select(m => new RequestMessage(m.Role.Value, m.Text)).ToList(),
                    Stream: true,
                    new UsageRequest(true),
                    _settings.Temperature,
                    _settings.Seed,
                    _settings.MaxOutputTokens,
                    _model.Provider),
                options: RequestJson)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ChatModelException("OpenRouter could not be reached.", ex);
        }

        // Disposing the response closes the connection, which is how cancelling stops the generation.
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadBodyAsync(response, cancellationToken);
                throw new ChatModelException($"OpenRouter returned {(int)response.StatusCode}: {ErrorDetailFromBody(body)}");
            }

            // OpenRouter can report an error with status 200 as a plain JSON body instead of a stream.
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var body = await ReadBodyAsync(response, cancellationToken);
                throw new ChatModelException($"OpenRouter returned {(int)response.StatusCode}: {ErrorDetailFromBody(body)}");
            }

            using var reader = new StreamReader(await OpenStreamAsync(response, cancellationToken));

            string? responseId = null, modelId = null, provider = null;
            ChatFinishReason? finish = null;
            long? inputTokens = null, outputTokens = null;
            decimal? cost = null;
            var done = false;

            while (!done)
            {
                var line = await ReadLineAsync(reader, cancellationToken);
                if (line is null)
                {
                    throw new ChatModelException("OpenRouter's answer stopped before it was finished.");
                }

                // Blank lines separate events; lines starting with ':' are comments such as ": OPENROUTER PROCESSING".
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line["data:".Length..].Trim();
                if (data == "[DONE]")
                {
                    done = true;
                    continue;
                }

                string? text = null;
                try
                {
                    using var chunk = JsonDocument.Parse(data);
                    var root = chunk.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        throw new ChatModelException("OpenRouter sent a chunk that isn't a JSON object.");
                    }

                    if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        throw new ChatModelException($"OpenRouter reported an error: {ErrorDetail(error)}");
                    }

                    responseId ??= String(root, "id");
                    modelId ??= String(root, "model");
                    provider ??= String(root, "provider");

                    if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array
                        && choices.GetArrayLength() > 0)
                    {
                        var choice = choices[0];
                        if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                        {
                            text = String(delta, "content");
                        }

                        var reason = String(choice, "finish_reason");
                        if (reason == "error")
                        {
                            throw new ChatModelException("OpenRouter stopped the answer with an error.");
                        }

                        if (reason is not null)
                        {
                            finish = new ChatFinishReason(reason);
                        }
                    }

                    if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    {
                        inputTokens = Long(usage, "prompt_tokens") ?? inputTokens;
                        outputTokens = Long(usage, "completion_tokens") ?? outputTokens;
                        if (usage.TryGetProperty("cost", out var c) && c.ValueKind == JsonValueKind.Number)
                        {
                            cost = c.GetDecimal();
                        }
                    }
                }
                catch (JsonException ex)
                {
                    throw new ChatModelException("OpenRouter sent a chunk that isn't valid JSON.", ex);
                }

                if (!string.IsNullOrEmpty(text))
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, text) { ResponseId = responseId, ModelId = modelId };
                }
            }

            var last = new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                ResponseId = responseId,
                ModelId = modelId,
                FinishReason = finish,
                AdditionalProperties = []
            };
            if (inputTokens is not null || outputTokens is not null)
            {
                last.Contents.Add(new UsageContent(new UsageDetails
                {
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens,
                    TotalTokenCount = (inputTokens ?? 0) + (outputTokens ?? 0)
                }));
            }

            if (cost is not null)
            {
                last.AdditionalProperties["cost"] = cost.Value;
            }

            if (provider is not null)
            {
                last.AdditionalProperties["provider"] = provider;
            }

            yield return last;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
        // The HttpClient belongs to whoever passed it in.
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ChatModelException("OpenRouter's connection dropped before it answered.", ex);
        }
    }

    private static async Task<Stream> OpenStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ChatModelException("OpenRouter's connection dropped before it answered.", ex);
        }
    }

    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadLineAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new ChatModelException("OpenRouter's connection dropped before the answer was finished.", ex);
        }
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    private static string ErrorDetailFromBody(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                return ErrorDetail(error);
            }
        }
        catch (JsonException)
        {
            // Not JSON: fall through to the generic text.
        }

        return "no error message";
    }

    private static string ErrorDetail(JsonElement error)
    {
        var message = error.ValueKind == JsonValueKind.Object ? String(error, "message") : null;
        message ??= "no error message";
        return message.Length <= MaxErrorDetailLength ? message : message[..MaxErrorDetailLength] + "...";
    }

    private sealed record RequestMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] string Content);

    private sealed record UsageRequest([property: JsonPropertyName("include")] bool Include);

    private sealed record Request(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("messages")] IReadOnlyList<RequestMessage> Messages,
        [property: JsonPropertyName("stream")] bool Stream,
        [property: JsonPropertyName("usage")] UsageRequest Usage,
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("seed")] int Seed,
        [property: JsonPropertyName("max_tokens")] int MaxTokens,
        [property: JsonPropertyName("provider")] ProviderPreferences Provider);
}
