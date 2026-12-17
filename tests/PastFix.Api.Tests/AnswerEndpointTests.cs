using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using PastFix.Api;
using PastFix.Assistant;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>POST /api/clients/{clientId}/answers: the event stream, its errors, cancellation and the usage row.</summary>
public class AnswerEndpointTests
{
    private const string OutlookQuestion = "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.";

    [Fact]
    public async Task Happy_path_streams_sources_text_citations_usage_and_done()
    {
        var chat = new ScriptedChatClient(
            Text("Recreate the Outlook profile "), Text("[dc-10"), Text("42] and let it resync."),
            Usage(1200, 80, 0.00012m), Finish("stop"));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        // sources first, then text and citations, then usage and done.
        Assert.Equal("sources", events[0].Event);
        Assert.Equal(["usage", "done"], events[^2..].Select(e => e.Event));
        var middle = events[1..^2];
        Assert.All(middle, e => Assert.Contains(e.Event, new[] { "delta", "citation" }));
        Assert.Contains(middle, e => e.Event == "delta");
        Assert.Equal(["DC-1042"], Citations(events));
        Assert.Equal("Recreate the Outlook profile [DC-1042] and let it resync.", Text(events));

        var sources = events[0].Data;
        Assert.Equal("keyword", sources.GetProperty("mode").GetString());
        Assert.Contains("DC-1042", SourceIds(events));
        var ticket = sources.GetProperty("sources").EnumerateArray().First(s => s.GetProperty("id").GetString() == "DC-1042");
        Assert.Equal(("ticket", "DC-1042"), (ticket.GetProperty("kind").GetString(), ticket.GetProperty("ticketId").GetString()));
        Assert.False(ticket.TryGetProperty("text", out _));

        var usage = events[^2].Data;
        Assert.Equal(ChatModels.MistralSmall32.Name, usage.GetProperty("model").GetString());
        Assert.Equal((1200, 80, 0.00012m, "openrouter"), (usage.GetProperty("inputTokens").GetInt32(),
            usage.GetProperty("outputTokens").GetInt32(), usage.GetProperty("costUsd").GetDecimal(),
            usage.GetProperty("costSource").GetString()));
        var done = events[^1].Data;
        Assert.False(done.GetProperty("refused").GetBoolean());
        Assert.False(done.GetProperty("truncated").GetBoolean());
        Assert.Equal(0, done.GetProperty("droppedCitations").GetInt32());

        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(sources.GetProperty("answerId").GetGuid(), row.Id);
        Assert.Equal(("dental-clinic", "completed", "keyword", ChatModels.MistralSmall32.Name), (row.ClientId, row.Status, row.SearchMode, row.ChatModel));
        Assert.Equal((SourceIds(events).Count, true), (row.SourcesSent, row.ModelCalled));
        Assert.Equal((1200, 80, 0.00012m, "openrouter"), (row.InputTokens, row.OutputTokens, row.CostUsd, row.CostSource));
        Assert.Equal(("DeepInfra", ScriptedChatClient.GenerationId), (row.Provider, row.GenerationId));
        Assert.Equal((false, false, 1, 0), (row.Refused, row.Truncated, row.CitationsValid, row.CitationsDropped));
        Assert.Null(row.ErrorCode);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task Refusal_sets_refused_and_removes_the_marker()
    {
        var chat = new ScriptedChatClient(Text("[NO_ANSWER] The sources don't say which toner to order."), Usage(900, 12, null), Finish("stop"));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.True(events[^1].Data.GetProperty("refused").GetBoolean());
        Assert.DoesNotContain("NO_ANSWER", Text(events));
        Assert.Contains("which toner to order", Text(events));
        Assert.Equal("estimate", events[^2].Data.GetProperty("costSource").GetString());
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("completed", (bool?)true), (row.Status, row.Refused));
    }

    [Fact]
    public async Task Truncated_answer_says_so()
    {
        var chat = new ScriptedChatClient(Text("Recreate the profile and"), Usage(900, 600, null), Finish("length"));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.True(events[^1].Data.GetProperty("truncated").GetBoolean());
        Assert.True(Assert.Single(await UsageRowsAsync(factory)).Truncated);
    }

    [Fact]
    public async Task No_sources_refuses_without_calling_the_model()
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", "zzqx flibbertigibbet");

        Assert.Empty(chat.Calls);
        Assert.Equal(["sources", "delta", "usage", "done"], events.Select(e => e.Event));
        Assert.Empty(SourceIds(events));
        Assert.Equal(AnswerService.NoSourcesMessage, Text(events));
        Assert.True(events[^1].Data.GetProperty("refused").GetBoolean());
        Assert.Equal(0, events[^2].Data.GetProperty("inputTokens").GetInt32());

        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("completed", false, 0, (bool?)true), (row.Status, row.ModelCalled, row.SourcesSent, row.Refused));
        Assert.Equal((0, 0, 0m), (row.InputTokens, row.OutputTokens, row.CostUsd));
    }

    [Fact]
    public async Task Model_failure_mid_stream_ends_with_an_error_event()
    {
        var chat = new ScriptedChatClient(Text("Recreate the "), Fail(new ChatModelException("Provider said: internal detail 42")));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal(["sources", "delta", "error"], events.Select(e => e.Event));
        Assert.Equal(AnswerErrorCodes.ModelUnavailable, events[^1].String("code"));
        Assert.DoesNotContain("internal detail", events[^1].String("message"));
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("failed", AnswerErrorCodes.ModelUnavailable), (row.Status, row.ErrorCode));
        Assert.Null(row.InputTokens);
        Assert.NotNull(row.CompletedAt);
    }

    [Fact]
    public async Task A_failed_row_keeps_the_generation_id_and_what_else_was_known()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var chat = new ScriptedChatClient(
            Delay(time, TimeSpan.FromMilliseconds(300)), Text("Recreate the "), Usage(1100, 4, null),
            Delay(time, TimeSpan.FromMilliseconds(200)), Fail(new ChatModelException("dropped")));
        await using var factory = await StartAsync(chat, time);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal("error", events[^1].Event);
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("failed", ScriptedChatClient.GenerationId, "DeepInfra"), (row.Status, row.GenerationId, row.Provider));
        Assert.Equal((300, 500), (row.FirstTokenMs, row.TotalMs));
        Assert.Equal((1100, 4, "estimate"), (row.InputTokens, row.OutputTokens, row.CostSource));
    }

    [Fact]
    public async Task Total_time_runs_from_the_start_of_the_request_to_done()
    {
        // The usage insert takes 100 ms; the model 300 ms to the first token and 500 ms in all.
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var chat = new ScriptedChatClient(
            Delay(time, TimeSpan.FromMilliseconds(300)), Text("Recreate the Outlook profile [DC-1042]."),
            Delay(time, TimeSpan.FromMilliseconds(200)), Usage(900, 10, null), Finish("stop"));
        await using var factory = new SlowUsageFactory(time) { ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var answered = await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        var refused = await AnswerAsync(http, "dental-clinic", "zzqx flibbertigibbet");

        var done = answered[^1].Data;
        Assert.Equal((300, 600), (done.GetProperty("firstTokenMs").GetInt32(), done.GetProperty("totalMs").GetInt32()));
        Assert.Equal(100, refused[^1].Data.GetProperty("totalMs").GetInt32());
        var rows = await UsageRowsAsync(factory);
        Assert.Equal([(300, 600), (0, 100)], rows.Select(r => (r.FirstTokenMs, r.TotalMs)));
    }

    [Fact]
    public async Task Unexpected_failure_is_an_internal_error_with_a_generic_message()
    {
        // HttpClient's own timeout throws TaskCanceledException, which is not the browser's cancellation.
        var chat = new ScriptedChatClient(Fail(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout")));
        await using var factory = await StartAsync(chat);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal(["sources", "error"], events.Select(e => e.Event));
        Assert.Equal((AnswerErrorCodes.Internal, AnswerService.InternalMessage), (events[^1].String("code"), events[^1].String("message")));
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("failed", AnswerErrorCodes.Internal), (row.Status, row.ErrorCode));
    }

    [Fact]
    public async Task First_token_timeout_ends_with_a_timeout_error()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var chat = new ScriptedChatClient(Delay(time, TimeSpan.FromSeconds(21)), Text("too late"));
        await using var factory = await StartAsync(chat, time);

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal(["sources", "error"], events.Select(e => e.Event));
        Assert.Equal(AnswerErrorCodes.Timeout, events[^1].String("code"));
        Assert.Contains("20 seconds", events[^1].String("message"));
        Assert.True(chat.WasCancelled);
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal(("failed", AnswerErrorCodes.Timeout), (row.Status, row.ErrorCode));
    }

    [Fact]
    public async Task Cancelling_the_request_cancels_the_model_call()
    {
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile "), WaitForCancel());
        await using var factory = await StartAsync(chat);
        var http = factory.CreateClient();
        using var cts = new CancellationTokenSource();

        using var request = new HttpRequestMessage(HttpMethod.Post, Url("dental-clinic")) { Content = JsonContent.Create(new { question = OutlookQuestion }) };
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        await foreach (var e in SseReader.ReadAsync(stream, cts.Token))
        {
            if (e.Event == "delta")
            {
                break;
            }
        }

        await chat.Waiting.WaitAsync(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        response.Dispose();

        Assert.True(await Eventually(() => Task.FromResult(chat.WasCancelled), TimeSpan.FromSeconds(1)), "The model call was not cancelled within 1 s.");
        Assert.True(await Eventually(async () => (await UsageRowsAsync(factory)).SingleOrDefault()?.Status == "cancelled", TimeSpan.FromSeconds(5)));
        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Null(row.ErrorCode);
        Assert.NotNull(row.CompletedAt);
        Assert.Equal(ScriptedChatClient.GenerationId, row.GenerationId);
        Assert.NotNull(row.FirstTokenMs);
    }

    [Theory]
    [InlineData("""{ "question": "" }""")]
    [InlineData("""{ "question": "   " }""")]
    [InlineData("""{ "mode": "keyword" }""")]
    [InlineData("""{ "question": "outlook", "mode": "semantic" }""")]
    [InlineData("""{ "question": "outlook", "mode": "" }""")]
    [InlineData("""{ "question": "outlook", "mode": "1" }""")]
    [InlineData("""{ "question": "outlook", "mode": "keyword,hybrid" }""")]
    [InlineData("""{ "question": "outlook", "mode": "hybrid" }""")]
    public async Task Bad_requests_are_400_and_never_reach_the_model(string body)
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = await StartAsync(chat);

        var response = await factory.CreateClient().PostAsync(Url("dental-clinic"), new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(chat.Calls);
        Assert.Empty(await UsageRowsAsync(factory));
    }

    [Fact]
    public async Task A_question_over_1000_characters_is_400()
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = await StartAsync(chat);
        var http = factory.CreateClient();

        var tooLong = await PostAsync(http, "dental-clinic", new string('a', AnswerService.MaxQuestionLength + 1));
        var longest = await PostAsync(http, "dental-clinic", "outlook " + new string('a', AnswerService.MaxQuestionLength - 8));

        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("1000 characters", await tooLong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, longest.StatusCode);
    }

    [Fact]
    public async Task Hybrid_with_a_failing_embedder_is_a_503_before_anything_is_recorded()
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = new DownEmbedderFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        var response = await PostAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(chat.Calls);
        Assert.Empty(await UsageRowsAsync(factory));
    }

    [Fact]
    public async Task Keyword_answers_work_while_the_embedder_is_down()
    {
        var chat = new ScriptedChatClient(Text("Recreate the profile [DC-1042]."), Usage(900, 10, null), Finish("stop"));
        await using var factory = new DownEmbedderFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion, mode: "keyword");

        Assert.Equal("done", events[^1].Event);
        Assert.Equal("keyword", Assert.Single(await UsageRowsAsync(factory)).SearchMode);
    }

    [Fact]
    public async Task Without_a_key_answers_are_503_and_health_says_so()
    {
        // The committed settings name a chat model, but there is no key (and no script).
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var response = await PostAsync(http, "dental-clinic", OutlookQuestion);
        var health = await http.GetFromJsonAsync<Api.HealthResponse>("/api/health");
        var search = await http.GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        // The public detail says nothing about the server's settings; the startup log line has the specifics.
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(AnswerAvailability.PublicDetail, body);
        Assert.DoesNotContain("OpenRouter", body);
        Assert.False(health!.Answers);
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        Assert.Empty(await UsageRowsAsync(factory));
    }

    [Fact]
    public async Task Health_reports_answers_when_a_chat_model_is_available()
    {
        await using var factory = await StartAsync(new ScriptedChatClient());

        var health = await factory.CreateClient().GetFromJsonAsync<Api.HealthResponse>("/api/health");

        Assert.True(health!.Answers);
    }

    [Fact]
    public async Task An_unknown_chat_model_stops_startup()
    {
        await using var factory = new ChatModelFactory("openai/gpt-4o");
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("OpenRouter:ChatModel", Messages(ex));
    }

    [Fact]
    public async Task A_database_that_refuses_the_usage_row_is_a_503_and_the_model_is_not_called()
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = new RefusingUsageFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        var response = await PostAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains(AnswerService.UsageUnavailableMessage, await response.Content.ReadAsStringAsync());
        Assert.Empty(chat.Calls);
    }

    [Fact]
    public async Task The_real_chat_client_is_never_resolved_in_tests()
    {
        await using var plain = new ApiFactory();
        await plain.InitializeAsync();
        await using var scripted = await StartAsync(new ScriptedChatClient());

        foreach (var factory in new[] { plain, scripted })
        {
            var clients = factory.Services.GetServices<IChatClient>().ToList();
            var only = Assert.Single(clients);
            Assert.IsNotType<OpenRouterChatClient>(only);
        }
    }

    [Fact]
    public async Task An_answer_whose_stream_never_ran_is_finished_as_cancelled()
    {
        // The browser left after the answer was prepared and before the first event: the model is never called. Since
        // M3 the start is only held in memory (plan 3.5), so there is no row until the answer is finished.
        var chat = new ScriptedChatClient(Text("never sent"), Finish("stop"));
        await using var factory = await StartAsync(chat);
        factory.CreateClient();
        var answers = factory.Services.GetRequiredService<AnswerService>();
        var modes = factory.Services.GetRequiredService<SearchModes>();
        var prepared = await answers.PrepareAsync(modes.For(null), "keyword", "dental-clinic", OutlookQuestion, CancellationToken.None);
        Assert.Empty(await UsageRowsAsync(factory));

        await answers.AbandonAsync(prepared);
        var late = await answers.StreamAsync(prepared).ToListAsync();

        var row = Assert.Single(await UsageRowsAsync(factory));
        Assert.Equal("cancelled", row.Status);
        Assert.NotNull(row.CompletedAt);
        Assert.Empty(late);
        Assert.Empty(chat.Calls);
    }

    [Fact]
    public async Task Abandoning_after_the_stream_ran_changes_nothing()
    {
        var chat = new ScriptedChatClient(Text("Recreate the profile [DC-1042]."), Usage(10, 5, 0.0001m), Finish("stop"));
        await using var factory = await StartAsync(chat);
        factory.CreateClient();
        var answers = factory.Services.GetRequiredService<AnswerService>();
        var modes = factory.Services.GetRequiredService<SearchModes>();
        var prepared = await answers.PrepareAsync(modes.For(null), "keyword", "dental-clinic", OutlookQuestion, CancellationToken.None);

        var events = await answers.StreamAsync(prepared).ToListAsync();
        await answers.AbandonAsync(prepared);

        Assert.IsType<DoneEvent>(events[^1]);
        Assert.Equal("completed", Assert.Single(await UsageRowsAsync(factory)).Status);
    }

    [Fact]
    public async Task A_response_that_cannot_be_written_leaves_the_row_cancelled_not_started()
    {
        // The endpoint has started the answer and returned its stream, but writing the response fails before the first
        // event (what a browser that left looks like). The stream never runs; the OnCompleted hook finishes the row.
        var chat = new ScriptedChatClient(Text("never sent"), Finish("stop"));
        await using var factory = new UnwritableResponseFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        try
        {
            using var response = await PostAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);
            await response.Content.ReadAsStringAsync();
        }
        catch (Exception)
        {
            // The request is expected to break.
        }

        Assert.True(await Eventually(
            async () => (await UsageRowsAsync(factory)).Count == 1 && (await UsageRowsAsync(factory))[0].Status == "cancelled",
            TimeSpan.FromSeconds(5)), "row: " + string.Join(",", (await UsageRowsAsync(factory)).Select(r => r.Status)) + " calls " + chat.Calls.Count);
        Assert.Empty(chat.Calls);
    }

    private sealed class UnwritableResponseFactory : ApiFactory
    {
        protected override void ReplaceServices(IServiceCollection services) =>
            services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, BreakWritesFilter>();
    }

    private sealed class BreakWritesFilter : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Path.Value!.EndsWith("/answers", StringComparison.Ordinal))
                {
                    var original = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()!;
                    context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>(new BrokenBody(original));
                }

                try
                {
                    await nextMiddleware();
                }
                catch (IOException)
                {
                    // Kestrel treats a write to a closed connection as an aborted request, not a server error;
                    // the test server would rethrow it to the client and skip the completion callbacks.
                }
            });
            next(app);
        };
    }

    private sealed class BrokenBody(Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature inner)
        : Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature
    {
        public Stream Stream => throw new IOException("The browser went away.");
        public System.IO.Pipelines.PipeWriter Writer => throw new IOException("The browser went away.");
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new IOException("The browser went away.");
        public Task CompleteAsync() => inner.CompleteAsync();
        public void DisableBuffering() => inner.DisableBuffering();
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
            throw new IOException("The browser went away.");
    }

    private static async Task<ApiFactory> StartAsync(ScriptedChatClient chat, TimeProvider? time = null)
    {
        var factory = new ApiFactory { ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        return factory;
    }

    private static async Task<bool> Eventually(Func<Task<bool>> condition, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (true)
        {
            if (await condition())
            {
                return true;
            }

            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(20);
        }
    }

    private static string Messages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        return string.Join(" | ", messages);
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

    private sealed class ChatModelFactory(string chatModel) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["OpenRouter:ChatModel"] = chatModel
        };
    }

    private sealed class RefusingUsageFactory : ApiFactory
    {
        protected override void ReplaceServices(IServiceCollection services)
        {
            services.RemoveAll<IAnswerUsageRecorder>();
            services.AddSingleton<IAnswerUsageRecorder>(new RefusingRecorder());
        }
    }

    private sealed class SlowUsageFactory(FakeTimeProvider time) : ApiFactory
    {
        protected override void ReplaceServices(IServiceCollection services)
        {
            services.RemoveAll<IAnswerUsageRecorder>();
            services.AddSingleton<IAnswerUsageRecorder>(sp => new SlowStartRecorder(
                sp.GetRequiredService<UsageLedger>(), time));
        }
    }

    private sealed class SlowStartRecorder(IAnswerUsageRecorder inner, FakeTimeProvider time) : IAnswerUsageRecorder
    {
        public Task StartAsync(AnswerStarted start, CancellationToken cancellationToken)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            return inner.StartAsync(start, cancellationToken);
        }

        public Task FinishAsync(Guid answerId, string clientId, AnswerFinished end, CancellationToken cancellationToken) =>
            inner.FinishAsync(answerId, clientId, end, cancellationToken);
    }

    private sealed class RefusingRecorder : IAnswerUsageRecorder
    {
        public Task StartAsync(AnswerStarted start, CancellationToken cancellationToken) =>
            throw new Npgsql.NpgsqlException("The database refused the connection.");

        public Task FinishAsync(Guid answerId, string clientId, AnswerFinished end, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Never started.");
    }
}
