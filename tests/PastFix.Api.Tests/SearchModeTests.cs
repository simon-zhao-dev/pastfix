using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.TestSupport;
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

        Assert.Equal(("ok", 5, "keyword", (string?)null), (health!.Status, health.Clients, health.SearchMode, health.EmbeddingModel));
        Assert.Equal(["keyword"], health.SearchModes);
    }

    [Fact]
    public async Task Health_reports_hybrid_when_configured()
    {
        await using var factory = ApiFactory.Hybrid();
        await factory.InitializeAsync();

        var health = await factory.CreateClient().GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.Equal(("ok", 5, "hybrid", "qwen/qwen3-embedding-8b"), (health!.Status, health.Clients, health.SearchMode, health.EmbeddingModel));
        Assert.Equal(["keyword", "hybrid"], health.SearchModes);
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
    [InlineData("Limits:AnswersPerHour", "0")]
    [InlineData("Limits:ConcurrentAnswers", "-1")]
    [InlineData("Limits:HybridPerHour", "0")]
    [InlineData("Limits:RequestsPerMinute", "0")]
    [InlineData("Limits:RequestsPerHour", "-5")]
    [InlineData("Limits:CpuSecondsPerDay", "0")]
    [InlineData("Limits:BytesOutPerDay", "0")]
    public async Task A_limit_that_is_not_positive_fails_at_startup(string setting, string value)
    {
        await using var factory = new SettingsFactory(new() { [setting] = value });
        await factory.InitializeAsync();

        var message = Messages(Assert.ThrowsAny<Exception>(() => factory.CreateClient()));

        Assert.Contains(setting, message);
        Assert.Contains("positive", message);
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
    public async Task Hybrid_outage_is_still_503_without_a_type()
    {
        // An embedding outage is not one of the pauses the app explains with a banner: no urn:pastfix type, and health
        // doesn't report a pause.
        await using var factory = new FailingOpenRouterFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var response = await http.GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook%20not%20syncing");
        var problem = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(problem.TryGetProperty("type", out var type) && type.GetString()!.StartsWith("urn:pastfix:", StringComparison.Ordinal),
            $"type: {type}");
        Assert.Null(health!.PauseReason);
        Assert.Null(health.PausedUntil);
        Assert.Equal(["keyword", "hybrid"], health.SearchModes);
    }

    [Fact]
    public async Task Hybrid_server_answers_keyword_requests_with_keyword_rankings()
    {
        // ?mode=keyword on a hybrid server must rank exactly like the committed keyword snapshot, all questions.
        await using var factory = ApiFactory.Hybrid();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var snapshot = KeywordRankings.ReadSnapshot();
        Assert.NotEmpty(snapshot);
        var viaApi = new List<KeywordRankings.QuestionRanking>();
        foreach (var q in snapshot)
        {
            var path = q.Kind == "ticket" ? "tickets" : "runbooks";
            var url = $"/api/clients/{q.Client}/{path}/search?mode=keyword&max={KeywordRankings.Depth}&q={Uri.EscapeDataString(q.Question)}";
            var results = q.Kind == "ticket"
                ? (await http.GetFromJsonAsync<List<TicketHit>>(url))!.Select(h => new KeywordRankings.RankedResult(h.TicketId, h.Score)).ToList()
                : (await http.GetFromJsonAsync<List<RunbookHit>>(url))!.Select(h => new KeywordRankings.RankedResult($"{h.RunbookId}#{h.Section}", h.Score)).ToList();
            viaApi.Add(q with { Results = results });
        }

        Assert.True(KeywordRankings.SameRankings(snapshot, viaApi));
    }

    [Fact]
    public async Task Keyword_requests_work_when_the_embedder_is_down()
    {
        await using var factory = new DownEmbedderFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        const string query = "/api/clients/dental-clinic/tickets/search?q=outlook%20not%20syncing";

        var keyword = await http.GetAsync(query + "&mode=keyword");
        var hybrid = await http.GetAsync(query + "&mode=hybrid");
        var byDefault = await http.GetAsync(query);

        Assert.Equal(HttpStatusCode.OK, keyword.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, hybrid.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, byDefault.StatusCode);
    }

    [Fact]
    public async Task Hybrid_request_on_a_keyword_server_is_400()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/api/clients/dental-clinic/tickets/search?mode=hybrid&q=outlook");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Hybrid search is not enabled on this server.", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("semantic")]
    [InlineData("")]
    [InlineData("keyword,hybrid")]
    [InlineData("%20hybrid")]
    [InlineData("keyword%20")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("Keyword,Hybrid")]
    public async Task Unknown_mode_is_400(string mode)
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var tickets = await http.GetAsync($"/api/clients/dental-clinic/tickets/search?mode={mode}&q=outlook");
        var runbooks = await http.GetAsync($"/api/clients/dental-clinic/runbooks/search?mode={mode}&q=outlook");

        Assert.Equal(HttpStatusCode.BadRequest, tickets.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, runbooks.StatusCode);
        Assert.Contains("'keyword' or 'hybrid'", await tickets.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("keyword")]
    [InlineData("KEYWORD")]
    public async Task Both_search_routes_accept_the_keyword_name(string mode)
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/clients/dental-clinic/tickets/search?mode={mode}&q=outlook")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"/api/clients/dental-clinic/runbooks/search?mode={mode}&q=outlook")).StatusCode);
    }

    [Fact]
    public async Task The_hybrid_name_is_accepted_on_the_search_routes_and_reaches_the_mode_check()
    {
        // On a keyword server a valid "hybrid" gets the "not enabled" 400, not the "use keyword or hybrid" one.
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/api/clients/dental-clinic/tickets/search?mode=Hybrid&q=outlook");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Hybrid search is not enabled", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Mode_names_are_case_insensitive()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        var response = await factory.CreateClient().GetAsync("/api/clients/dental-clinic/tickets/search?mode=Keyword&q=outlook");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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

    private sealed class DownEmbedderFactory : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Search:Mode"] = "hybrid",
            ["OpenRouter:EmbeddingModel"] = HybridModel.Slug
        };

        protected override IQueryEmbedder QueryEmbedder => new ThrowingEmbedder();
    }

    private sealed class ThrowingEmbedder : IQueryEmbedder
    {
        public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken) =>
            throw new SearchUnavailableException("The embedding service is down.");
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
