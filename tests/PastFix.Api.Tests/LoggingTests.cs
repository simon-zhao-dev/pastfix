using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PastFix.Api;
using PastFix.Core.Search;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>
/// Logging without text (plan 8.3): one line of counts per answer, and never the question, a search query, the answer
/// or the visitor's address in any line at any level. The app's real appsettings.json levels apply, so
/// Microsoft.AspNetCore stays at Warning and the request URL with its ?q= is not logged.
/// </summary>
public class LoggingTests
{
    private const string Client = "dental-clinic";
    private const string CanaryQuestion = "zq-canary-question-8f3a how did we fix outlook sync";
    private const string CanaryQuery = "zq-canary-query-5d1c";
    private const string CanaryAddress = "203.0.113.77";

    private static ScriptedChatClient Chat() => new(Text("Recreate the profile [DC-1042]."), Usage(120, 45, 0.0003m), Finish("stop"));

    private static async Task<LogFactory> StartAsync(
        InMemoryLogProvider logs, bool hybrid = false, string? defaultLevel = null, ScriptedChatClient? chat = null, TimeProvider? time = null)
    {
        var settings = new Dictionary<string, string?> { ["Proxy:TrustForwardedHeaders"] = "true" };
        if (defaultLevel is not null)
        {
            // Everything our own code could log, with Microsoft.AspNetCore still at the real Warning.
            settings["Logging:LogLevel:Default"] = defaultLevel;
        }

        var factory = new LogFactory(logs, settings, hybrid) { ScriptedChat = chat ?? Chat(), Time = time };
        await factory.InitializeAsync();
        return factory;
    }

    private static async Task GoThroughEverythingAsync(LogFactory factory)
    {
        var http = factory.CreateClient();
        var events = await AnswerAsync(http, Client, CanaryQuestion);
        Assert.Contains(events, e => e.Event == "done");

        foreach (var kind in new[] { "tickets", "runbooks" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/clients/{Client}/{kind}/search?q={CanaryQuery}");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", CanaryAddress);
            using var response = await http.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        // A turned-away request and a failed one are logged too.
        using var bad = await PostAsync(http, "no-such-client", CanaryQuestion);
        Assert.False(bad.IsSuccessStatusCode);
        using var withAddress = new HttpRequestMessage(HttpMethod.Post, Url(Client)) { Content = JsonContent.Create(new { question = CanaryQuestion }) };
        withAddress.Headers.TryAddWithoutValidation("X-Forwarded-For", CanaryAddress);
        using var answered = await http.SendAsync(withAddress, HttpCompletionOption.ResponseContentRead);
        Assert.True(answered.IsSuccessStatusCode);
    }

    private static void AssertNoCanary(InMemoryLogProvider logs, string canary)
    {
        Assert.NotEmpty(logs.Entries);
        Assert.DoesNotContain(logs.Entries, e => e.Everything.Contains(canary, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "Trace")]
    public async Task No_log_line_contains_the_question_or_the_query(bool hybrid, string? level)
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs, hybrid, level);
        await GoThroughEverythingAsync(factory);

        AssertNoCanary(logs, "canary-question");
        AssertNoCanary(logs, "canary-query");
        AssertNoCanary(logs, "outlook sync");
        // The answer text.
        AssertNoCanary(logs, "Recreate the profile");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Trace")]
    public async Task No_log_line_contains_the_visitor_address(string? level)
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs, defaultLevel: level);
        await GoThroughEverythingAsync(factory);

        AssertNoCanary(logs, CanaryAddress);
        AssertNoCanary(logs, "203.0.113");
        var key = factory.Services.GetRequiredService<VisitorKey>().From(System.Net.IPAddress.Parse(CanaryAddress));
        AssertNoCanary(logs, key);
    }

    [Fact]
    public async Task Request_urls_are_not_logged_because_AspNetCore_stays_at_Warning()
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs, defaultLevel: "Trace");
        await GoThroughEverythingAsync(factory);

        Assert.DoesNotContain(logs.Entries, e => e.Category.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal) && e.Level < LogLevel.Warning);
        Assert.DoesNotContain(logs.Entries, e => e.Everything.Contains("/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Answer_log_line_has_the_counts()
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs);
        var events = await AnswerAsync(factory.CreateClient(), Client, CanaryQuestion);
        var id = events.Single(e => e.Event == "sources").Data.GetProperty("answerId").GetString();
        var row = Assert.Single(await UsageRowsAsync(factory));

        var line = Assert.Single(logs.Entries, e => e.EventId.Name == "AnswerFinished");
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Equal("PastFix.Assistant.AnswerService", line.Category);
        Assert.Equal(row.Id.ToString(), line.State["AnswerId"]?.ToString());
        Assert.Equal(id, line.State["AnswerId"]?.ToString());
        Assert.Equal(Client, line.State["ClientId"]);
        Assert.Equal("keyword", line.State["Mode"]);
        Assert.Equal("Completed", line.State["Status"]?.ToString());
        Assert.Equal(row.SourcesSent, line.State["Sources"]);
        Assert.Equal(120, line.State["InputTokens"]);
        Assert.Equal(45, line.State["OutputTokens"]);
        Assert.Equal(0.0003m, line.State["CostUsd"]);
        Assert.Equal(row.FirstTokenMs, line.State["FirstTokenMs"]);
        Assert.Equal(row.TotalMs, line.State["TotalMs"]);
        Assert.Equal(row.CitationsValid, line.State["CitationsValid"]);
        Assert.Equal(row.CitationsDropped, line.State["CitationsDropped"]);
        Assert.Null(line.State["ErrorCode"]);
    }

    [Fact]
    public async Task A_failed_answer_logs_its_error_code()
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs, chat: new ScriptedChatClient(Fail(new InvalidOperationException("boom"))));
        await AnswerAsync(factory.CreateClient(), Client, CanaryQuestion);

        var line = Assert.Single(logs.Entries, e => e.EventId.Name == "AnswerFinished");
        Assert.Equal("Failed", line.State["Status"]?.ToString());
        Assert.NotNull(line.State["ErrorCode"]);
    }

    [Fact]
    public async Task Rejections_log_the_reason_only()
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs);
        var service = factory.Services.GetRequiredService<RejectionCounter>();
        service.Count(RejectionReasons.AnswerLimit);

        var line = Assert.Single(logs.Entries, e => e.EventId.Name == "RequestTurnedAway");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Equal(RejectionReasons.AnswerLimit, line.State["Reason"]);
        Assert.Equal(["Reason", "Suppressed"], line.State.Keys.Where(k => k != "{OriginalFormat}"));
        Assert.Equal(0, line.State["Suppressed"]);
    }

    [Fact]
    public async Task Rejection_warnings_are_throttled_per_reason_per_minute()
    {
        var logs = new InMemoryLogProvider();
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(UsageLedgerTests.Noon());
        await using var factory = await StartAsync(logs, time: time);
        var rejections = factory.Services.GetRequiredService<RejectionCounter>();
        List<LogEntry> Lines(string reason) =>
            [.. logs.Entries.Where(e => e.EventId.Name == "RequestTurnedAway" && (string?)e.State["Reason"] == reason)];

        for (var i = 0; i < 100; i++)
        {
            rejections.Count(RejectionReasons.AnswerLimit);
        }

        Assert.Single(Lines(RejectionReasons.AnswerLimit));
        rejections.Count(RejectionReasons.Busy);
        Assert.Single(Lines(RejectionReasons.Busy));

        time.Advance(TimeSpan.FromMinutes(1));
        rejections.Count(RejectionReasons.AnswerLimit);
        var lines = Lines(RejectionReasons.AnswerLimit);
        Assert.Equal(2, lines.Count);
        Assert.Equal(99, lines[1].State["Suppressed"]);
        Assert.Contains("99 more", lines[1].Message);
        // The counts themselves stay exact.
        Assert.Equal(101, rejections.For(DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime))[RejectionReasons.AnswerLimit]);
    }

    [Fact]
    public async Task Flush_and_startup_lines_are_structured_counts()
    {
        var logs = new InMemoryLogProvider();
        await using var factory = await StartAsync(logs);
        await AnswerAsync(factory.CreateClient(), Client, CanaryQuestion);
        await factory.Services.GetRequiredService<UsageLedger>().FlushAsync();

        var flush = logs.Entries.First(e => e.EventId.Name == "UsageFlushed");
        Assert.Equal(LogLevel.Information, flush.Level);
        Assert.True((int)flush.State["Rows"]! > 0);
        Assert.IsType<bool>(flush.State["Woke"]);

        var phases = Assert.Single(logs.Entries, e => e.EventId.Name == "StartupPhases");
        Assert.Equal(LogLevel.Information, phases.Level);
        foreach (var key in new[] { "StateFileMs", "KnowledgeMs", "TotalMs", "Source" })
        {
            Assert.True(phases.State.ContainsKey(key), key);
        }
    }

    private sealed class LogFactory(InMemoryLogProvider logs, Dictionary<string, string?> settings, bool hybrid) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => hybrid
            ? new Dictionary<string, string?>(settings) { ["Search:Mode"] = "hybrid", ["OpenRouter:EmbeddingModel"] = HybridModel.Slug }
            : settings;

        protected override IQueryEmbedder? QueryEmbedder => hybrid
            ? new FakeEmbedder(Enumerable.Repeat(0.01f, HybridModel.Model.Dimensions).ToArray())
            : null;

        protected override void ReplaceServices(IServiceCollection services) =>
            services.AddSingleton<ILoggerProvider>(logs);
    }
}
