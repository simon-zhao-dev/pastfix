using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PastFix.Api;
using PastFix.Core.Search;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>The per-visitor and total limits, their problem responses, and the count of turned-away requests.</summary>
public class RateLimitTests
{
    private const string Question = "How did we fix Outlook sync last time?";
    private const string Client = "dental-clinic";

    private static ScriptedChatClient QuickChat() => new(Text("Recreate the profile [dc-1042]."), Usage(10, 5, 0.0001m), Finish("stop"));

    private static async Task<LimitFactory> StartAsync(Dictionary<string, string?> settings, ScriptedChatClient? chat = null, bool hybrid = false)
    {
        settings["Proxy:TrustForwardedHeaders"] = "true";
        var factory = new LimitFactory(settings, hybrid) { ScriptedChat = chat ?? QuickChat() };
        await factory.InitializeAsync();
        return factory;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpMethod method, string url, string visitor, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", visitor);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<HttpResponseMessage> AskAsync(HttpClient http, string visitor, string? question = Question, string? mode = null) =>
        await SendAsync(http, HttpMethod.Post, Url(Client), visitor, new { question, mode });

    private static async Task<string> TypeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString()!;

    [Fact]
    public async Task Eleventh_answer_in_an_hour_is_429_with_retry_after_and_type()
    {
        await using var factory = await StartAsync(new() { ["Limits:AnswersPerHour"] = "10" });
        var http = factory.CreateClient();

        for (var i = 0; i < 10; i++)
        {
            using var ok = await AskAsync(http, "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            await SseReader.ReadAllAsync(ok);
        }

        using var limited = await AskAsync(http, "1.1.1.1");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("urn:pastfix:problem:answer-limit", await TypeAsync(limited));
        var wait = int.Parse(Assert.Single(limited.Headers.GetValues("Retry-After")));
        Assert.InRange(wait, 1, 3600);
        Assert.Equal("nosniff", Assert.Single(limited.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(1, factory.Services.GetRequiredService<RejectionCounter>().Today("answer-limit"));
    }

    [Fact]
    public async Task Limit_is_per_visitor()
    {
        await using var factory = await StartAsync(new() { ["Limits:AnswersPerHour"] = "1" });
        var http = factory.CreateClient();

        using (var first = await AskAsync(http, "1.1.1.1"))
        {
            await SseReader.ReadAllAsync(first);
        }

        using var again = await AskAsync(http, "1.1.1.1");
        using var other = await AskAsync(http, "2.2.2.2");

        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Bad_requests_do_not_use_the_allowance()
    {
        await using var factory = await StartAsync(new() { ["Limits:AnswersPerHour"] = "10" });
        var http = factory.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            using var noQuestion = await AskAsync(http, "1.1.1.1", question: null);
            Assert.Equal(HttpStatusCode.BadRequest, noQuestion.StatusCode);
            using var noClient = await SendAsync(http, HttpMethod.Post, Url("no-such-client"), "1.1.1.1", new { question = Question });
            Assert.Equal(HttpStatusCode.BadRequest, noClient.StatusCode);
        }

        for (var i = 0; i < 10; i++)
        {
            using var ok = await AskAsync(http, "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            await SseReader.ReadAllAsync(ok);
        }

        Assert.Equal(0, factory.Services.GetRequiredService<RejectionCounter>().Today("answer-limit"));
    }

    [Fact]
    public async Task Fifth_concurrent_answer_is_busy()
    {
        var chat = new ScriptedChatClient(Text("Working on it "), WaitForCancel());
        await using var factory = await StartAsync(new() { ["Limits:ConcurrentAnswers"] = "4" }, chat);
        var http = factory.CreateClient();

        var running = new List<HttpResponseMessage>();
        for (var i = 0; i < 4; i++)
        {
            var response = await AskAsync(http, $"10.0.0.{i}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            running.Add(response);
        }

        using var fifth = await AskAsync(http, "10.0.0.9");

        Assert.Equal(HttpStatusCode.TooManyRequests, fifth.StatusCode);
        Assert.Equal("urn:pastfix:problem:busy", await TypeAsync(fifth));
        Assert.Equal("5", Assert.Single(fifth.Headers.GetValues("Retry-After")));
        Assert.Equal(1, factory.Services.GetRequiredService<RejectionCounter>().Today("busy"));

        // A slot is free again once an answer ends.
        running[0].Dispose();
        var freed = await Eventually(async () =>
        {
            using var again = await AskAsync(http, "10.0.0.10");
            var ok = again.StatusCode == HttpStatusCode.OK;
            return ok;
        });
        Assert.True(freed);
        running.ForEach(r => r.Dispose());
    }

    [Fact]
    public async Task Busy_rejection_does_not_use_the_allowance()
    {
        var chat = new ScriptedChatClient(Text("Working on it "), WaitForCancel());
        await using var factory = await StartAsync(new() { ["Limits:ConcurrentAnswers"] = "1", ["Limits:AnswersPerHour"] = "2" }, chat);
        var http = factory.CreateClient();

        using var running = await AskAsync(http, "10.0.0.1");
        Assert.Equal(HttpStatusCode.OK, running.StatusCode);

        // Five busy answers from one visitor: with an allowance of 2 they would be limited, not busy, if they cost one.
        for (var i = 0; i < 5; i++)
        {
            using var busy = await AskAsync(http, "10.0.0.2");
            Assert.Equal("urn:pastfix:problem:busy", await TypeAsync(busy));
        }

        running.Dispose();
        Assert.True(await Eventually(async () =>
        {
            using var again = await AskAsync(http, "10.0.0.2");
            return again.StatusCode == HttpStatusCode.OK;
        }));
        Assert.Equal(0, factory.Services.GetRequiredService<RejectionCounter>().Today("answer-limit"));
    }

    [Fact]
    public async Task Answer_that_fails_before_streaming_does_not_use_the_allowance()
    {
        await using var factory = new LimitFactory(
            new() { ["Limits:AnswersPerHour"] = "1", ["Limits:ConcurrentAnswers"] = "1", ["Proxy:TrustForwardedHeaders"] = "true" },
            hybrid: true, embedder: new FailingEmbedder()) { ScriptedChat = QuickChat() };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var failed = await AskAsync(http, "1.1.1.1", mode: "hybrid");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        }

        // The allowance (1) and the only slot (1) are both still there.
        using var ok = await AskAsync(http, "1.1.1.1", mode: "keyword");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        await SseReader.ReadAllAsync(ok);
        Assert.Equal(0, factory.Services.GetRequiredService<RejectionCounter>().Today("answer-limit"));
        Assert.Equal(0, factory.Services.GetRequiredService<RejectionCounter>().Today("busy"));
    }

    private sealed class FailingEmbedder : IQueryEmbedder
    {
        public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken) =>
            throw new PastFix.Core.SearchUnavailableException("The embedding service is down.");
    }

    [Fact]
    public async Task Keyword_search_works_when_answers_are_limited()
    {
        await using var factory = await StartAsync(new() { ["Limits:AnswersPerHour"] = "1" });
        var http = factory.CreateClient();
        using (var first = await AskAsync(http, "1.1.1.1"))
        {
            await SseReader.ReadAllAsync(first);
        }

        using var limited = await AskAsync(http, "1.1.1.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        foreach (var url in new[]
                 {
                     $"/api/clients/{Client}/runbooks/search?q=outlook", $"/api/clients/{Client}/tickets/search?q=outlook",
                     $"/api/clients/{Client}/tickets/DC-1042", "/api/health", "/api/clients"
                 })
        {
            using var response = await SendAsync(http, HttpMethod.Get, url, "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Hybrid_search_is_limited_per_visitor()
    {
        await using var factory = await StartAsync(new() { ["Limits:HybridPerHour"] = "2" }, hybrid: true);
        var http = factory.CreateClient();
        var url = $"/api/clients/{Client}/tickets/search?mode=hybrid&q=";
        var q = Uri.EscapeDataString(QuestionFiles.Texts(QuestionFiles.All[0]).First());

        for (var i = 0; i < 2; i++)
        {
            using var ok = await SendAsync(http, HttpMethod.Get, url + q, "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await SendAsync(http, HttpMethod.Get, url + q, "1.1.1.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("urn:pastfix:problem:hybrid-limit", await TypeAsync(limited));

        using var other = await SendAsync(http, HttpMethod.Get, url + q, "2.2.2.2");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);

        // Keyword search is not touched by the hybrid allowance.
        using var keyword = await SendAsync(http, HttpMethod.Get, $"/api/clients/{Client}/tickets/search?mode=keyword&q=outlook", "1.1.1.1");
        Assert.Equal(HttpStatusCode.OK, keyword.StatusCode);
    }

    [Fact]
    public async Task Six_hundred_and_first_request_in_an_hour_is_429()
    {
        // The hourly cap is the one that bites: spread the requests so the per-minute cap never does.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var settings = new Dictionary<string, string?> { ["Limits:RequestsPerMinute"] = "60", ["Limits:RequestsPerHour"] = "600" };
        settings["Proxy:TrustForwardedHeaders"] = "true";
        await using var factory = new LimitFactory(settings, false) { ScriptedChat = QuickChat(), Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        for (var i = 0; i < 600; i++)
        {
            using var ok = await SendAsync(http, HttpMethod.Get, "/api/health", "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        using var limited = await SendAsync(http, HttpMethod.Get, "/api/health", "1.1.1.1");

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("urn:pastfix:problem:request-limit", await TypeAsync(limited));
        Assert.True(limited.Headers.Contains("Retry-After"));
        Assert.Equal("nosniff", Assert.Single(limited.Headers.GetValues("X-Content-Type-Options")));
        using var other = await SendAsync(http, HttpMethod.Get, "/api/health", "2.2.2.2");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task Sixty_first_request_in_a_minute_is_429_and_the_minute_resets()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var settings = new Dictionary<string, string?> { ["Limits:RequestsPerMinute"] = "60", ["Proxy:TrustForwardedHeaders"] = "true" };
        await using var factory = new LimitFactory(settings, false) { ScriptedChat = QuickChat(), Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        for (var i = 0; i < 60; i++)
        {
            using var ok = await SendAsync(http, HttpMethod.Get, "/api/health", "1.1.1.1");
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var limited = await SendAsync(http, HttpMethod.Get, "/api/health", "1.1.1.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);

        time.Advance(TimeSpan.FromSeconds(61));
        using var later = await SendAsync(http, HttpMethod.Get, "/api/health", "1.1.1.1");
        Assert.Equal(HttpStatusCode.OK, later.StatusCode);
    }

    [Fact]
    public async Task Rejections_are_counted_by_reason_only()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var settings = new Dictionary<string, string?> { ["Limits:AnswersPerHour"] = "1", ["Proxy:TrustForwardedHeaders"] = "true" };
        await using var factory = new LimitFactory(settings, false) { ScriptedChat = QuickChat(), Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        using (var first = await AskAsync(http, "1.1.1.1"))
        {
            await SseReader.ReadAllAsync(first);
        }

        for (var i = 0; i < 3; i++)
        {
            using var limited = await AskAsync(http, "1.1.1.1");
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        }

        var counts = factory.Services.GetRequiredService<RejectionCounter>().Snapshot();
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        Assert.Equal([((today, "answer-limit"), 3)], counts.Select(c => (c.Key, c.Value)).ToList());

        // The only row written for answers is the one that ran: nothing about the rejected requests is stored.
        Assert.Single(await UsageRowsAsync(factory));
    }

    private static async Task<bool> Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    private sealed class LimitFactory(Dictionary<string, string?> settings, bool hybrid, IQueryEmbedder? embedder = null) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => hybrid
            ? new Dictionary<string, string?>(settings)
            {
                ["Search:Mode"] = "hybrid",
                ["OpenRouter:EmbeddingModel"] = HybridModel.Slug
            }
            : settings;

        protected override IQueryEmbedder? QueryEmbedder => hybrid
            ? embedder ?? new StoredQueryEmbedder(QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, HybridModel)).ToList())
            : null;
    }
}
