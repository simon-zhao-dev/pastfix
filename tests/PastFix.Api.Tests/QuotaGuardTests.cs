using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using PastFix.Api;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>The soft quota guard (plan 6.3): stops search and answers at 80% of F1's daily quotas, with a readable 503.</summary>
public class QuotaGuardTests
{
    private const string Origin = "https://app.example";
    private const string Search = "/api/clients/dental-clinic/tickets/search?q=outlook";
    private const string Lookup = "/api/clients/dental-clinic/tickets/DC-1042";

    private static ScriptedChatClient Chat() => new(Text("Recreate the profile [DC-1042]."), Usage(10, 5, 0.0001m), Finish("stop"));

    private static async Task<QuotaFactory> StartAsync(
        FakeTimeProvider? time = null, ScriptedChatClient? chat = null, TimeSpan? cpu = null)
    {
        var factory = new QuotaFactory(cpu ?? TimeSpan.Zero) { ScriptedChat = chat ?? Chat(), Time = time ?? new FakeTimeProvider(UsageLedgerTests.Noon()) };
        await factory.InitializeAsync();
        return factory;
    }

    private static async Task<HttpResponseMessage> GetWithOriginAsync(HttpClient http, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Origin", Origin);
        return await http.SendAsync(request);
    }

    private static async Task<string> TypeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString()!;

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        return condition();
    }

    [Fact]
    public async Task At_80_percent_bytes_search_and_answers_are_503_daily_quota_with_cors()
    {
        var chat = Chat();
        await using var factory = await StartAsync(chat: chat);
        var http = factory.CreateClient();
        var meter = factory.Services.GetRequiredService<QuotaMeter>();

        meter.AddResponse(79_999 - QuotaMeter.ResponseOverheadBytes);
        using (var under = await http.GetAsync(Search))
        {
            Assert.Equal(HttpStatusCode.OK, under.StatusCode);
        }

        // 132,000 of 165,000 bytes is 80%; whatever the search just cost took it over.
        meter.AddResponse(52_000 - QuotaMeter.ResponseOverheadBytes);
        using var search = await GetWithOriginAsync(http, Search);
        using var lookup = await GetWithOriginAsync(http, Lookup);
        using var answer = await PostAsync(http, "dental-clinic", "How did we fix Outlook sync?");

        foreach (var response in new[] { search, lookup, answer })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("urn:pastfix:problem:daily-quota", await TypeAsync(response));
            Assert.Equal(12 * 3600, response.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        }

        Assert.Equal(Origin, Assert.Single(search.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal(Origin, Assert.Single(lookup.Headers.GetValues("Access-Control-Allow-Origin")));
        var detail = JsonDocument.Parse(await search.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString();
        Assert.Equal(
            "The demo has used most of today's free Azure allowance and is resting until 00:00 UTC (in 12 hours). "
            + "Nothing is billed; it just stops.", detail);
        Assert.Empty(chat.Calls);
        var rejections = factory.Services.GetRequiredService<RejectionCounter>();
        Assert.Equal(3, rejections.Today("daily-quota"));
        Assert.Equal(0, rejections.Today("answer-limit"));
    }

    [Fact]
    public async Task At_80_percent_cpu_search_is_503_too()
    {
        await using var factory = await StartAsync(cpu: TimeSpan.FromSeconds(2879));
        var http = factory.CreateClient();
        using (var under = await http.GetAsync(Search))
        {
            Assert.Equal(HttpStatusCode.OK, under.StatusCode);
        }

        factory.Cpu = TimeSpan.FromSeconds(2880);
        using var over = await http.GetAsync(Search);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, over.StatusCode);
        Assert.Equal("urn:pastfix:problem:daily-quota", await TypeAsync(over));
    }

    [Fact]
    public async Task Health_still_answers_and_reports_pause_until_midnight_utc()
    {
        await using var factory = await StartAsync(chat: Chat());
        var http = factory.CreateClient();
        factory.Services.GetRequiredService<QuotaMeter>().AddResponse(140_000);

        using var response = await http.GetAsync("/api/health");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var health = JsonSerializer.Deserialize<HealthResponse>(bytes, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(("ok", false, UsageLedgerTests.Noon().Date.AddDays(1), "daily-quota"),
            (health!.Status, health.Answers, health.PausedUntil!.Value.UtcDateTime, health.PauseReason));
        Assert.True(bytes.Length < 400, "Health stays tiny.");
    }

    [Fact]
    public async Task Counters_survive_a_restart_through_the_state_file()
    {
        var dir = DemoApiFactory.NewStateDir();
        var time = new FakeTimeProvider(UsageLedgerTests.Noon());
        DatabaseLogins logins;
        QuotaTotals before;
        await using (var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = Chat(), Time = time })
        {
            await factory.InitializeAsync();
            factory.Services.GetRequiredService<QuotaMeter>().AddResponse(50_000);
            before = factory.Services.GetRequiredService<QuotaMeter>().Today();
            await factory.Ledger.SaveAsync();
            logins = factory.DatabaseLogins;
        }

        var saved = await StateFile.ReadAsync(dir);
        Assert.Equal(before.BytesOut, saved!.Quota.BytesOut);

        await using var restarted = new DemoApiFactory { StateDir = dir, Logins = logins, ScriptedChat = Chat(), Time = time };
        await restarted.InitializeAsync();
        var after = restarted.Services.GetRequiredService<QuotaMeter>().Today();

        Assert.Equal(before.BytesOut, after.BytesOut);
        Assert.True(after.CpuMs >= before.CpuMs);
    }

    [Fact]
    public async Task Counters_reset_at_midnight_utc()
    {
        var time = new FakeTimeProvider(UsageLedgerTests.Noon());
        await using var factory = await StartAsync(time);
        var http = factory.CreateClient();
        factory.Services.GetRequiredService<QuotaMeter>().AddResponse(140_000);
        using (var resting = await http.GetAsync(Search))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resting.StatusCode);
        }

        time.Advance(TimeSpan.FromHours(12.5));
        using var morning = await http.GetAsync(Search);

        Assert.Equal(HttpStatusCode.OK, morning.StatusCode);
        Assert.True(factory.Services.GetRequiredService<QuotaMeter>().Today().BytesOut < 50_000);
    }

    [Fact]
    public async Task Bytes_count_includes_the_per_response_overhead()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        var meter = factory.Services.GetRequiredService<QuotaMeter>();

        var body = await http.GetByteArrayAsync("/api/health");

        Assert.True(await EventuallyAsync(() => meter.Today().BytesOut == QuotaMeter.ResponseOverheadBytes + body.Length),
            $"Counted {meter.Today().BytesOut}, expected {QuotaMeter.ResponseOverheadBytes + body.Length}.");
    }

    [Fact]
    public async Task A_streamed_answer_counts_its_events()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        var meter = factory.Services.GetRequiredService<QuotaMeter>();

        using var response = await PostAsync(http, "dental-clinic", "How did we fix Outlook sync last time?");
        var events = await response.Content.ReadAsStringAsync();

        Assert.True(await EventuallyAsync(() => meter.Today().BytesOut >= QuotaMeter.ResponseOverheadBytes + events.Length));
    }

    /// <summary>Small limits and a processor time the test sets, so the guard acts without real load.</summary>
    private sealed class QuotaFactory(TimeSpan cpu) : ApiFactory
    {
        public TimeSpan Cpu { get; set; } = cpu;

        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Cors:Origins:0"] = Origin,
            // 1,000 times smaller than the real quota, so the tests reach 80% with small numbers.
            ["Limits:BytesOutPerDay"] = "165000",
        };

        protected override void ReplaceServices(IServiceCollection services)
        {
            services.RemoveAll<QuotaMeter>();
            services.AddSingleton(sp => new QuotaMeter(sp.GetRequiredService<UsageLedger>(), () => Cpu));
        }
    }
}
