using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace PastFix.Embeddings;

/// <summary>Thrown when OpenRouter answers with an error or with something that isn't the embeddings asked for.</summary>
public sealed class OpenRouterException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Embeddings from OpenRouter's /embeddings endpoint. A small client of its own rather than the OpenAI SDK, because the
/// request carries OpenRouter's "provider" object, which the OpenAI SDK has no field for.
/// Sends the texts exactly as given: prefixes are the caller's job, so documents and queries can differ.
/// </summary>
public sealed class OpenRouterEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int MaxErrorDetailLength = 200;

    private static readonly JsonSerializerOptions RequestJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly OpenRouterOptions _options;
    private readonly OpenRouterModel _model;
    private readonly EmbeddingGeneratorMetadata _metadata;

    public OpenRouterEmbeddingGenerator(HttpClient http, OpenRouterOptions options, OpenRouterModel model)
    {
        _http = http;
        _options = options;
        _model = model;
        _metadata = new EmbeddingGeneratorMetadata("openrouter", new Uri(options.BaseUrl), model.Model.Name, model.Model.Dimensions);
    }

    public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var inputs = values.ToList();
        if (inputs.Count == 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("OpenRouter:ApiKey is not set.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_options.BaseUrl.TrimEnd('/')}/embeddings")
        {
            Content = JsonContent.Create(
                new Request(_model.Model.Name, inputs, "float", _model.DimensionsToSend, _model.Provider),
                options: RequestJson)
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return Parse(response, body, inputs.Count);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"OpenRouter did not answer within {_options.Timeout.TotalSeconds:0.#} seconds.");
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType == typeof(EmbeddingGeneratorMetadata) ? _metadata
        : serviceKey is null && serviceType.IsInstanceOfType(this) ? this
        : null;

    public void Dispose()
    {
        // The HttpClient belongs to whoever passed it in.
    }

    private GeneratedEmbeddings<Embedding<float>> Parse(HttpResponseMessage response, string body, int expectedCount)
    {
        JsonDocument json;
        try
        {
            json = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new OpenRouterException($"OpenRouter returned {(int)response.StatusCode} with a body that isn't JSON.", ex);
        }

        using (json)
        {
            var root = json.RootElement;

            // OpenRouter can report an error with status 200, so the body is checked as well as the status.
            if (!response.IsSuccessStatusCode || (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out _)))
            {
                throw new OpenRouterException($"OpenRouter returned {(int)response.StatusCode}: {ErrorDetail(root)}");
            }

            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array)
            {
                throw new OpenRouterException("OpenRouter's answer has no embeddings.");
            }

            var vectors = new float[]?[expectedCount];
            foreach (var item in data.EnumerateArray())
            {
                var index = item.GetProperty("index").GetInt32();
                if (index < 0 || index >= expectedCount || vectors[index] is not null)
                {
                    throw new OpenRouterException($"OpenRouter's answer has an unexpected embedding index {index}.");
                }

                var vector = item.GetProperty("embedding").EnumerateArray().Select(v => v.GetSingle()).ToArray();
                if (vector.Length != _model.Model.Dimensions)
                {
                    throw new OpenRouterException(
                        $"OpenRouter returned {vector.Length} dimensions, but {_model.Model.Name} has {_model.Model.Dimensions}.");
                }

                vectors[index] = vector;
            }

            if (vectors.Any(v => v is null))
            {
                throw new OpenRouterException(
                    $"OpenRouter returned {data.GetArrayLength()} embeddings for {expectedCount} texts.");
            }

            var result = new GeneratedEmbeddings<Embedding<float>>(vectors.Select(v => new Embedding<float>(v!)));
            if (root.TryGetProperty("usage", out var usage))
            {
                result.Usage = new UsageDetails
                {
                    InputTokenCount = usage.TryGetProperty("prompt_tokens", out var tokens) ? tokens.GetInt64() : null,
                    TotalTokenCount = usage.TryGetProperty("total_tokens", out var total) ? total.GetInt64() : null
                };
                if (usage.TryGetProperty("cost", out var cost) && cost.ValueKind == JsonValueKind.Number)
                {
                    result.AdditionalProperties = new() { ["cost"] = cost.GetDecimal() };
                }
            }

            return result;
        }
    }

    private static string ErrorDetail(JsonElement root)
    {
        var message = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var text)
            && text.ValueKind == JsonValueKind.String
                ? text.GetString()!
                : "no error message";
        return message.Length <= MaxErrorDetailLength ? message : message[..MaxErrorDetailLength] + "...";
    }

    private sealed record Request(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] IReadOnlyList<string> Input,
        [property: JsonPropertyName("encoding_format")] string EncodingFormat,
        [property: JsonPropertyName("dimensions")] int? Dimensions,
        [property: JsonPropertyName("provider")] ProviderPreferences Provider);
}
