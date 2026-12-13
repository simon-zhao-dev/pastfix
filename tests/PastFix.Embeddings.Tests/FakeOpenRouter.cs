using System.Net;
using System.Text;
using System.Text.Json;
using PastFix.Core.Search;

namespace PastFix.Embeddings.Tests;

/// <summary>An HTTP handler that stands in for OpenRouter: records each request and answers as told.</summary>
public sealed class FakeOpenRouter(Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> answer)
    : HttpMessageHandler
{
    public const string Key = "test-key-do-not-log";

    public List<(HttpRequestMessage Request, JsonElement Body)> Requests { get; } = [];

    /// <summary>Answers every request with one vector per input, each filled with its input's position.</summary>
    public static FakeOpenRouter Embedding(int dimensions) =>
        new((_, body, _) =>
        {
            var count = JsonDocument.Parse(body).RootElement.GetProperty("input").GetArrayLength();
            var data = Enumerable.Range(0, count)
                .Select(i => new { @object = "embedding", index = i, embedding = Enumerable.Repeat((float)(i + 1), dimensions) });
            return Task.FromResult(Json(HttpStatusCode.OK, new
            {
                @object = "list",
                data,
                model = "m",
                usage = new { prompt_tokens = 7 * count, total_tokens = 7 * count, cost = 0.0000014m }
            }));
        });

    public static FakeOpenRouter Answering(HttpStatusCode status, string body) =>
        new((_, _, _) => Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));

    /// <summary>Never answers; only cancellation ends the request.</summary>
    public static FakeOpenRouter Hanging() =>
        new(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        });

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static OpenRouterModel TwoDimensions(string queryPrefix = "") => new(
        new MeasuredModel(new EmbeddingModel("test/model", 2, "", queryPrefix), "test-model", "test/model@1", 0.01m),
        DimensionsToSend: null,
        new ProviderPreferences(Only: ["host"], Order: null, AllowFallbacks: null, DataCollection: "deny"));

    public OpenRouterEmbeddingGenerator Generator(OpenRouterModel model, TimeSpan? timeout = null, string? key = Key) =>
        new(new HttpClient(this), new OpenRouterOptions
        {
            BaseUrl = "https://openrouter.test/api/v1",
            ApiKey = key,
            Timeout = timeout ?? TimeSpan.FromSeconds(10)
        }, model);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, JsonDocument.Parse(body.Length == 0 ? "null" : body).RootElement.Clone()));
        return await answer(request, body, cancellationToken);
    }
}
