using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.Embeddings.Tests;

public class OpenRouterEmbeddingGeneratorTests
{
    public static TheoryData<string> Models() => new(OpenRouterModels.All.Select(m => m.Measured.Slug));

    [Theory]
    [MemberData(nameof(Models))]
    public async Task Request_has_model_inputs_dimensions_float_encoding_and_provider_preferences(string slug)
    {
        var model = OpenRouterModels.ForSlug(slug);
        var openRouter = FakeOpenRouter.Embedding(model.Model.Dimensions);

        await openRouter.Generator(model).GenerateAsync(["first text", "second text"]);

        var (request, body) = Assert.Single(openRouter.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://openrouter.test/api/v1/embeddings", request.RequestUri!.ToString());
        Assert.Equal($"Bearer {FakeOpenRouter.Key}", request.Headers.Authorization!.ToString());

        Assert.Equal(model.Model.Name, body.GetProperty("model").GetString());
        Assert.Equal(new[] { "first text", "second text" }, body.GetProperty("input").EnumerateArray().Select(i => i.GetString()));
        Assert.Equal("float", body.GetProperty("encoding_format").GetString());
        if (model.DimensionsToSend is { } dimensions)
        {
            Assert.Equal(dimensions, body.GetProperty("dimensions").GetInt32());
        }
        else
        {
            Assert.False(body.TryGetProperty("dimensions", out _));
        }

        // The provider object is sent exactly as registered, with unset fields left out.
        var expectedProvider = slug == "openai-text-embedding-3-small"
            ? """{"only":["openai","azure"],"data_collection":"deny"}"""
            : """{"order":["deepinfra"],"allow_fallbacks":false,"data_collection":"deny"}""";
        Assert.Equal(expectedProvider, body.GetProperty("provider").GetRawText());
    }

    [Fact]
    public async Task Vectors_come_back_in_input_order()
    {
        // The answer lists the second text's vector first; "index" says which input each belongs to.
        var openRouter = new FakeOpenRouter((_, _, _) => Task.FromResult(FakeOpenRouter.Json(HttpStatusCode.OK, new
        {
            data = new[]
            {
                new { index = 1, embedding = new[] { 0f, 1f } },
                new { index = 0, embedding = new[] { 1f, 0f } }
            }
        })));

        var result = await openRouter.Generator(FakeOpenRouter.TwoDimensions()).GenerateAsync(["a", "b"]);

        Assert.Equal(new[] { 1f, 0f }, result[0].Vector.ToArray());
        Assert.Equal(new[] { 0f, 1f }, result[1].Vector.ToArray());
    }

    [Fact]
    public async Task Usage_and_cost_are_reported()
    {
        var openRouter = FakeOpenRouter.Embedding(2);

        var result = await openRouter.Generator(FakeOpenRouter.TwoDimensions()).GenerateAsync(["a", "b"]);

        Assert.Equal(14, result.Usage!.InputTokenCount);
        Assert.Equal(0.0000014m, result.AdditionalProperties!["cost"]);
    }

    [Fact]
    public async Task Documents_are_sent_without_a_prefix()
    {
        var openRouter = FakeOpenRouter.Embedding(2);

        await openRouter.Generator(FakeOpenRouter.TwoDimensions(queryPrefix: "query: ")).GenerateAsync(["Printer offline"]);

        Assert.Equal("Printer offline", Assert.Single(openRouter.Requests).Body.GetProperty("input")[0].GetString());
    }

    [Fact]
    public async Task Query_prefix_is_prepended()
    {
        var openRouter = FakeOpenRouter.Embedding(4096);
        var qwen = OpenRouterModels.Qwen3Embedding8B;
        var embedder = new EmbeddingGeneratorQueryEmbedder(openRouter.Generator(qwen), qwen.Model);

        await embedder.EmbedQueryAsync("printer offline", CancellationToken.None);

        Assert.Equal(
            "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:printer offline",
            Assert.Single(openRouter.Requests).Body.GetProperty("input")[0].GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData((HttpStatusCode)529)]
    public async Task Server_error_is_unavailable(HttpStatusCode status)
    {
        var openRouter = FakeOpenRouter.Answering(status, """{"error":{"code":500,"message":"Provider returned error"}}""");

        var ex = await Assert.ThrowsAsync<SearchUnavailableException>(() => Embed(openRouter));

        Assert.Equal(EmbeddingGeneratorQueryEmbedder.UnavailableMessage, ex.Message);
        Assert.IsType<OpenRouterException>(ex.InnerException);
        Assert.DoesNotContain(FakeOpenRouter.Key, ex.ToString());
    }

    public static TheoryData<string, string> MalformedAnswers() => new()
    {
        { "error with status 200", """{"error":{"code":502,"message":"No provider available"}}""" },
        { "too few vectors", """{"data":[{"index":0,"embedding":[1,0]}]}""" },
        { "too many vectors", """{"data":[{"index":0,"embedding":[1,0]},{"index":1,"embedding":[1,0]},{"index":2,"embedding":[1,0]}]}""" },
        { "wrong dimensions", """{"data":[{"index":0,"embedding":[1,0,0]},{"index":1,"embedding":[1,0,0]}]}""" },
        { "duplicate index", """{"data":[{"index":0,"embedding":[1,0]},{"index":0,"embedding":[1,0]}]}""" },
        { "no data", """{"object":"list"}""" },
        { "not JSON", "<html>Bad gateway</html>" }
    };

    [Theory]
    [MemberData(nameof(MalformedAnswers))]
    public async Task Malformed_response_is_an_error(string because, string body)
    {
        // Two texts are sent, so one vector or three are both wrong.
        var generator = FakeOpenRouter.Answering(HttpStatusCode.OK, body).Generator(FakeOpenRouter.TwoDimensions());

        var ex = await Assert.ThrowsAsync<OpenRouterException>(() => generator.GenerateAsync(["a", "b"]));

        Assert.False(string.IsNullOrWhiteSpace(ex.Message), because);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task OpenRouters_error_message_is_kept_for_the_logs(HttpStatusCode status)
    {
        // OpenRouter can report an error with status 200. Its message says why, which the logs need.
        var generator = FakeOpenRouter.Answering(status, """{"error":{"code":502,"message":"No provider available"}}""")
            .Generator(FakeOpenRouter.TwoDimensions());

        var ex = await Assert.ThrowsAsync<OpenRouterException>(() => generator.GenerateAsync(["a"]));

        Assert.Contains("No provider available", ex.Message);
        Assert.Contains(((int)status).ToString(), ex.Message);
    }

    [Theory]
    [InlineData("""{"error":{"code":502,"message":"No provider available"}}""")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"index":0,"embedding":[1,0,0]}]}""")]
    public async Task Malformed_response_is_unavailable_to_search(string body)
    {
        var ex = await Assert.ThrowsAsync<SearchUnavailableException>(
            () => Embed(FakeOpenRouter.Answering(HttpStatusCode.OK, body)));

        Assert.IsType<OpenRouterException>(ex.InnerException);
    }

    [Fact]
    public async Task Timeout_is_unavailable()
    {
        var openRouter = FakeOpenRouter.Hanging();
        var generator = openRouter.Generator(FakeOpenRouter.TwoDimensions(), timeout: TimeSpan.FromMilliseconds(50));
        var embedder = new EmbeddingGeneratorQueryEmbedder(generator, FakeOpenRouter.TwoDimensions().Model);

        var ex = await Assert.ThrowsAsync<SearchUnavailableException>(() => embedder.EmbedQueryAsync("printer", CancellationToken.None));

        Assert.IsType<TimeoutException>(ex.InnerException);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_unavailable()
    {
        var openRouter = FakeOpenRouter.Hanging();
        var embedder = new EmbeddingGeneratorQueryEmbedder(
            openRouter.Generator(FakeOpenRouter.TwoDimensions()), FakeOpenRouter.TwoDimensions().Model);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => embedder.EmbedQueryAsync("printer", cancellation.Token));

        Assert.IsNotType<SearchUnavailableException>(ex);
    }

    [Fact]
    public async Task Missing_key_is_unavailable_and_nothing_is_sent()
    {
        var openRouter = FakeOpenRouter.Embedding(2);
        var embedder = new EmbeddingGeneratorQueryEmbedder(
            openRouter.Generator(FakeOpenRouter.TwoDimensions(), key: null), FakeOpenRouter.TwoDimensions().Model);

        var ex = await Assert.ThrowsAsync<SearchUnavailableException>(() => embedder.EmbedQueryAsync("printer", CancellationToken.None));

        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Empty(openRouter.Requests);
    }

    [Fact]
    public void Generator_describes_itself()
    {
        var generator = FakeOpenRouter.Embedding(2).Generator(OpenRouterModels.OpenAiTextEmbedding3Small);

        var metadata = Assert.IsType<EmbeddingGeneratorMetadata>(generator.GetService(typeof(EmbeddingGeneratorMetadata)));

        Assert.Equal("openrouter", metadata.ProviderName);
        Assert.Equal("openai/text-embedding-3-small", metadata.DefaultModelId);
        Assert.Equal(1536, metadata.DefaultModelDimensions);
    }

    private static Task<float[]> Embed(FakeOpenRouter openRouter)
    {
        var model = FakeOpenRouter.TwoDimensions();
        return new EmbeddingGeneratorQueryEmbedder(openRouter.Generator(model), model.Model)
            .EmbedQueryAsync("printer", CancellationToken.None);
    }
}

public class OpenRouterModelsTests
{
    [Fact]
    public void OpenRouter_routing_matches_the_preregistration()
    {
        var small = OpenRouterModels.OpenAiTextEmbedding3Small;
        Assert.Same(EmbeddingModels.OpenAiTextEmbedding3Small, small.Measured);
        Assert.Equal(1536, small.DimensionsToSend);
        Assert.Equal(new[] { "openai", "azure" }, small.Provider.Only);
        Assert.Null(small.Provider.Order);
        Assert.Null(small.Provider.AllowFallbacks);
        Assert.Equal("deny", small.Provider.DataCollection);

        var qwen = OpenRouterModels.Qwen3Embedding8B;
        Assert.Same(EmbeddingModels.Qwen3Embedding8B, qwen.Measured);
        Assert.Null(qwen.DimensionsToSend);
        Assert.Null(qwen.Provider.Only);
        Assert.Equal(new[] { "deepinfra" }, qwen.Provider.Order);
        Assert.False(qwen.Provider.AllowFallbacks);
        Assert.Equal("deny", qwen.Provider.DataCollection);

        Assert.Equal(EmbeddingModels.OpenRouterCandidates, OpenRouterModels.All.Select(m => m.Measured));
    }

    [Fact]
    public void Unknown_or_local_model_is_a_configuration_error()
    {
        Assert.Throws<InvalidOperationException>(() => OpenRouterModels.ForSlug("nomic-embed-text-v1.5"));
        Assert.Throws<InvalidOperationException>(() => OpenRouterModels.ForSlug(""));
    }
}
