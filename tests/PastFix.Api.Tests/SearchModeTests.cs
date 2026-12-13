using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PastFix.Core.Search;
using PastFix.Embeddings;

namespace PastFix.Api.Tests;

/// <summary>The Search:Mode setting, what hybrid mode needs at startup, and what happens when embedding fails.</summary>
public class SearchModeTests
{
    [Fact]
    public async Task Tests_never_see_the_real_OpenRouter_key()
    {
        // The developer's key is in user-secrets. Tests run as "Testing", which doesn't load them.
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var config = factory.Services.GetRequiredService<IConfiguration>();

        Assert.Equal("Testing", factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName);
        Assert.True(string.IsNullOrEmpty(config["OpenRouter:ApiKey"]));
    }

    [Fact]
    public async Task Health_reports_keyword_by_default()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var health = await factory.CreateClient().GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.Equal(new HealthResponse("ok", 5, "keyword", EmbeddingModel: null), health);
    }

    [Fact]
    public async Task Health_reports_hybrid_when_configured()
    {
        await using var factory = ApiFactory.Hybrid();
        await factory.InitializeAsync();

        var health = await factory.CreateClient().GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.Equal(new HealthResponse("ok", 5, "hybrid", "qwen/qwen3-embedding-8b"), health);
    }

    [Fact]
    public async Task Fresh_config_starts_without_a_key()
    {
        // The committed settings plus a database: no key, no mode, no model.
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Hybrid_without_a_key_fails_at_startup()
    {
        await using var factory = new SettingsFactory(new() { ["Search:Mode"] = "hybrid", ["OpenRouter:EmbeddingModel"] = ApiFactory.HybridModel.Slug });
        await factory.InitializeAsync();

        var message = Messages(Assert.ThrowsAny<Exception>(() => factory.CreateClient()));

        Assert.Contains("OpenRouter:ApiKey", message);
        Assert.Contains("Search:Mode=keyword", message);
    }

    [Theory]
    [InlineData("nomic-embed-text-v1.5")]
    [InlineData("")]
    [InlineData("text-embedding-3-large")]
    public async Task Hybrid_with_a_model_that_was_not_measured_fails_at_startup(string slug)
    {
        await using var factory = new SettingsFactory(new() { ["Search:Mode"] = "hybrid", ["OpenRouter:EmbeddingModel"] = slug, ["OpenRouter:ApiKey"] = "test-key" });
        await factory.InitializeAsync();

        Assert.Contains("OpenRouter:EmbeddingModel", Messages(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
    }

    [Fact]
    public async Task An_unknown_mode_fails_at_startup()
    {
        await using var factory = new SettingsFactory(new() { ["Search:Mode"] = "semantic" });
        await factory.InitializeAsync();

        Assert.Contains("Search:Mode", Messages(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
    }

    [Fact]
    public async Task Embedding_failure_is_a_503_problem()
    {
        // The real embedder, over OpenRouter answering 502 for every call.
        await using var factory = new FailingOpenRouterFactory();
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook%20not%20syncing");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(EmbeddingGeneratorQueryEmbedder.UnavailableMessage, body);
        Assert.DoesNotContain("DC-1042", body);
        Assert.DoesNotContain("ticketId", body);
    }

    [Fact]
    public async Task Very_long_query_is_a_bad_request()
    {
        // The limit is the same in both modes. Keyword mode can answer the longest allowed query, so it shows that
        // the limit is exact; in hybrid mode, too-long queries are rejected before anything is embedded.
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var longest = await http.GetAsync($"/api/clients/dental-clinic/tickets/search?q={new string('a', Endpoints.MaxQueryLength)}");
        var tooLong = await http.GetAsync($"/api/clients/dental-clinic/tickets/search?q={new string('a', Endpoints.MaxQueryLength + 1)}");
        var tooLongRunbooks = await http.GetAsync($"/api/clients/dental-clinic/runbooks/search?q={new string('a', Endpoints.MaxQueryLength + 1)}");

        Assert.Equal(HttpStatusCode.OK, longest.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLongRunbooks.StatusCode);
        Assert.Contains("at most 1000 characters", await tooLong.Content.ReadAsStringAsync());
    }

    internal static string Messages(Exception ex)
    {
        var messages = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        return string.Join(" | ", messages);
    }

    private sealed class SettingsFactory(Dictionary<string, string?> settings) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => settings;
    }

    private sealed class FailingOpenRouterFactory : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Search:Mode"] = "hybrid",
            ["OpenRouter:EmbeddingModel"] = HybridModel.Slug
        };

        protected override IQueryEmbedder QueryEmbedder
        {
            get
            {
                var model = OpenRouterModels.ForSlug(HybridModel.Slug);
                var http = new HttpClient(new BadGateway());
                var options = new OpenRouterOptions { ApiKey = "test-key-do-not-log" };
                return new EmbeddingGeneratorQueryEmbedder(new OpenRouterEmbeddingGenerator(http, options, model), model.Model);
            }
        }
    }

    private sealed class BadGateway : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("""{"error":{"message":"Provider returned error","code":502}}""")
            });
    }
}
