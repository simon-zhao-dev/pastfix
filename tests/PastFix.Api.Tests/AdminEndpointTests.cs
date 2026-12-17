using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using PastFix.Api;
using PastFix.Storage;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>
/// The admin API behind Microsoft Entra ID, tested with tokens signed by a test key (no network: JwtBearer is given the
/// key instead of the tenant's metadata).
/// </summary>
public class AdminEndpointTests : IDisposable
{
    private const string Usage = "/api/admin/usage";

    private readonly TestTokens _tokens = new();

    public void Dispose() => _tokens.Dispose();

    private async Task<AdminFactory> StartAsync(UsageFlush? seed = null, ScriptedChatClient? chat = null, bool streamTest = false, FakeTimeProvider? time = null)
    {
        var factory = new AdminFactory(_tokens, seed, streamTest) { Time = time ?? new FakeTimeProvider(UsageLedgerTests.Noon()), ScriptedChat = chat };
        await factory.InitializeAsync();
        return factory;
    }

    private static HttpRequestMessage Get(string url, string? token = null, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }

        return request;
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient http, string url, string? token)
    {
        using var response = await http.SendAsync(Get(url, token));
        return response.StatusCode;
    }

    [Fact]
    public async Task Anonymous_is_401()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(http, Usage, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(http, "/api/admin/request-info", null));
    }

    [Fact]
    public async Task Valid_token_without_the_role_is_403()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(http, Usage, _tokens.Issue(roles: [])));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(http, Usage, _tokens.Issue(roles: ["Other.Role"])));
    }

    [Fact]
    public async Task Role_but_another_oid_is_403()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden,
            await StatusAsync(http, Usage, _tokens.Issue(objectId: "44444444-4444-4444-4444-444444444444")));
    }

    [Fact]
    public async Task Wrong_audience_is_401()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized,
            await StatusAsync(http, Usage, _tokens.Issue(audience: "55555555-5555-5555-5555-555555555555")));
    }

    [Fact]
    public async Task Wrong_signing_key_wrong_issuer_and_expired_tokens_are_401()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        using var other = new TestTokens();
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(http, Usage, other.Admin()));
        Assert.Equal(HttpStatusCode.Unauthorized,
            await StatusAsync(http, Usage, _tokens.Issue(issuer: "https://login.microsoftonline.com/another-tenant/v2.0")));
        Assert.Equal(HttpStatusCode.Unauthorized,
            await StatusAsync(http, Usage, _tokens.Issue(expires: DateTime.UtcNow.AddHours(-1))));
    }

    [Fact]
    public async Task Admin_with_matching_numbers_is_200()
    {
        await using var factory = await StartAsync(Seeded());
        var http = factory.CreateClient();

        using var response = await http.SendAsync(Get(Usage + "?days=7", _tokens.Admin()));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();

        var today = json.GetProperty("today");
        Assert.Equal(0.25m, today.GetProperty("capUsd").GetDecimal());
        Assert.Equal(0.0061m, today.GetProperty("costUsd").GetDecimal());
        Assert.Equal(5, today.GetProperty("answers").GetInt64());
        Assert.Equal(2, today.GetProperty("answered").GetInt64());
        Assert.Equal(1, today.GetProperty("refused").GetInt64());
        Assert.Equal(1, today.GetProperty("failed").GetInt64());
        Assert.Equal(1, today.GetProperty("cancelled").GetInt64());
        Assert.Equal(0, today.GetProperty("running").GetInt32());
        Assert.Equal(3, today.GetProperty("idsRemoved").GetInt64());
        Assert.Equal(3_600_000, today.GetProperty("cpuLimitMs").GetInt64());
        Assert.Equal(165_000_000, today.GetProperty("bytesLimit").GetInt64());
        Assert.Equal(0.8, today.GetProperty("guardFraction").GetDouble());
        Assert.True(today.GetProperty("databaseBytes").GetInt64() > 0);

        var days = json.GetProperty("days").EnumerateArray().ToList();
        Assert.Equal(7, days.Count);
        var todayRow = days[^1];
        Assert.Equal(5, todayRow.GetProperty("answers").GetInt64());
        Assert.Equal(0.00305m, todayRow.GetProperty("costPerAnswer").GetDecimal());
        Assert.Equal(450, todayRow.GetProperty("firstTokenP50Ms").GetDouble());
        Assert.Equal(2500, todayRow.GetProperty("totalP50Ms").GetDouble());
        Assert.Equal(1, todayRow.GetProperty("hybridAnswers").GetInt64());
        Assert.Equal(4, todayRow.GetProperty("keywordAnswers").GetInt64());
        Assert.Equal(3, todayRow.GetProperty("idsRemoved").GetInt64());

        var yesterday = days[^2];
        Assert.Equal(0, yesterday.GetProperty("answers").GetInt64());
        Assert.Equal(JsonValueKind.Null, yesterday.GetProperty("costPerAnswer").ValueKind);
        Assert.Equal(5000, yesterday.GetProperty("cpuMs").GetInt64());
        Assert.Equal(1000, yesterday.GetProperty("bytesOut").GetInt64());
        Assert.Equal(3, yesterday.GetProperty("rejected").GetInt32());
        Assert.Equal(0, yesterday.GetProperty("idsRemoved").GetInt64());

        var older = days[^3];
        Assert.Equal(1, older.GetProperty("answered").GetInt64());
        Assert.Equal(0.001m, older.GetProperty("costUsd").GetDecimal());
        Assert.Equal(3, older.GetProperty("idsRemoved").GetInt64());

        var clients = json.GetProperty("clients").EnumerateArray().ToDictionary(c => c.GetProperty("clientId").GetString()!);
        Assert.Equal(["accounting-firm", "dental-clinic"], clients.Keys.Order());
        var dental = clients["dental-clinic"];
        // Over the whole period: today's three rows and the one from two days ago.
        Assert.Equal(4, dental.GetProperty("answers").GetInt64());
        Assert.Equal(2, dental.GetProperty("answered").GetInt64());
        Assert.Equal(1, dental.GetProperty("refused").GetInt64());
        Assert.Equal(1, dental.GetProperty("failed").GetInt64());
        Assert.Equal(0.0041m, dental.GetProperty("costUsd").GetDecimal());
        Assert.Equal(5, dental.GetProperty("idsRemoved").GetInt64());
        var accounting = clients["accounting-firm"];
        Assert.Equal(2, accounting.GetProperty("answers").GetInt64());
        Assert.Equal(1, accounting.GetProperty("idsRemoved").GetInt64());
    }

    [Fact]
    public async Task Todays_figures_include_what_is_not_flushed_yet()
    {
        var chat = new ScriptedChatClient(
            Text("Recreate the Outlook profile [DC-1042], as in HL-2302."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = await StartAsync(chat: chat);
        var http = factory.CreateClient();
        var ledger = factory.Services.GetRequiredService<UsageLedger>();
        // The database was not touched for over 4 minutes, so the finished answer waits in the state file.
        ((FakeTimeProvider)factory.Time!).Advance(DatabaseActivity.AwakeWindow + TimeSpan.FromSeconds(1));

        using var answer = await PostAsync(http, "dental-clinic", "How did we fix Outlook sync last time? New emails not showing in Outlook.");
        await answer.Content.ReadAsStringAsync();
        Assert.Single(ledger.Pending);
        Assert.Equal(0, await FlushedAnswersAsync(factory));

        using var response = await http.SendAsync(Get(Usage, _tokens.Admin()));
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        var today = json.GetProperty("today");
        Assert.Equal(0.0002m, today.GetProperty("costUsd").GetDecimal());
        Assert.Equal(1, today.GetProperty("answers").GetInt64());
        Assert.Equal(1, today.GetProperty("pendingRows").GetInt32());
        Assert.Equal(1, today.GetProperty("idsRemoved").GetInt64());
        Assert.Equal(1, json.GetProperty("days").EnumerateArray().Last().GetProperty("idsRemoved").GetInt64());
        var dental = Assert.Single(json.GetProperty("clients").EnumerateArray(), c => c.GetProperty("clientId").GetString() == "dental-clinic");
        Assert.Equal(1, dental.GetProperty("idsRemoved").GetInt64());
    }

    [Fact]
    public async Task Rejections_and_quota_of_today_come_from_memory()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        factory.Services.GetRequiredService<RejectionCounter>().Count(RejectionReasons.Busy);
        factory.Services.GetRequiredService<RejectionCounter>().Count(RejectionReasons.Busy);
        factory.Services.GetRequiredService<QuotaMeter>().AddResponse(1000);

        using var response = await http.SendAsync(Get(Usage, _tokens.Admin()));
        var today = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("today");
        var rejection = Assert.Single(today.GetProperty("rejections").EnumerateArray());
        Assert.Equal("busy", rejection.GetProperty("reason").GetString());
        Assert.Equal(2, rejection.GetProperty("count").GetInt32());
        Assert.Equal(1000 + QuotaMeter.ResponseOverheadBytes, today.GetProperty("bytesOut").GetInt64());
    }

    [Theory]
    [InlineData("days=0")]
    [InlineData("days=91")]
    [InlineData("days=-1")]
    public async Task Days_outside_1_to_90_is_400(string query)
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(http, $"{Usage}?{query}", _tokens.Admin()));
    }

    [Fact]
    public async Task Admin_routes_are_404_when_admin_is_not_configured()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(http, Usage, _tokens.Admin()));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(http, "/api/admin/request-info", null));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(http, Usage, null));
    }

    [Fact]
    public async Task Public_routes_stay_anonymous_with_admin_configured()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "/api/health", null));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "/api/clients", null));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "/api/clients/dental-clinic/tickets/search?q=outlook", null));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(http, "/api/clients/dental-clinic/tickets/DC-1042", null));
    }

    [Fact]
    public async Task Admin_response_is_no_store()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();
        foreach (var token in new[] { null, _tokens.Issue(roles: []), _tokens.Admin() })
        {
            foreach (var url in new[] { Usage, "/api/admin/request-info" })
            {
                using var response = await http.SendAsync(Get(url, token));
                Assert.Equal("no-store", Assert.Single(response.Headers.GetValues("Cache-Control")));
            }
        }
    }

    [Fact]
    public async Task Request_info_shows_only_the_callers_own_request()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();

        using var first = await http.SendAsync(Get("/api/admin/request-info", _tokens.Admin(), "203.0.113.9"));
        var firstBody = await first.Content.ReadAsStringAsync();
        using var second = await http.SendAsync(Get("/api/admin/request-info", _tokens.Admin(), "198.51.100.7"));
        var secondBody = await second.Content.ReadAsStringAsync();

        var info = JsonDocument.Parse(firstBody).RootElement;
        Assert.Equal("203.0.113.9", info.GetProperty("remoteAddress").GetString());
        Assert.Equal("203.0.113.9", info.GetProperty("forwardedFor").GetString());
        Assert.True(info.GetProperty("forwardedHeadersTrusted").GetBoolean());
        Assert.Equal(["forwardedFor", "forwardedHeadersTrusted", "remoteAddress", "scheme"],
            info.EnumerateObject().Select(p => p.Name).Order());

        // The second caller's answer holds the second caller's address only, whatever came before it.
        Assert.Contains("198.51.100.7", secondBody);
        Assert.DoesNotContain("203.0.113.9", secondBody);

        // Without a forwarded header there is none to show.
        using var plain = await http.SendAsync(Get("/api/admin/request-info", _tokens.Admin()));
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(await plain.Content.ReadAsStringAsync()).RootElement.GetProperty("forwardedFor").ValueKind);
    }

    // Today: 2 answered (dental keyword 0.002, accounting hybrid 0.004 less), 1 refused, 1 failed, 1 cancelled.
    // Two days ago: one answered at 0.001. Yesterday: quota 5000 ms and 1000 bytes, 3 busy rejections.
    private static UsageFlush Seeded()
    {
        var noon = UsageLedgerTests.Noon();
        AnswerUsageRecord Row(string client, string mode, string status, decimal cost, bool refused, int? first, int? total,
            DateTimeOffset at, string? error = null, int? idsRemoved = 0) =>
            new(Guid.NewGuid(), client, at, mode, "mistralai/mistral-small-3.2-24b-instruct", 8, !refused, at.AddSeconds(3), status,
                null, null, 100, 10, cost, "openrouter", refused, false, 1, 0, first, total, error, idsRemoved);

        return new UsageFlush(
        [
            Row("dental-clinic", "keyword", "completed", 0.0020m, false, 500, 2000, noon, idsRemoved: 2),
            Row("accounting-firm", "hybrid", "completed", 0.0030m, false, 400, 3000, noon.AddMinutes(1), idsRemoved: 1),
            Row("dental-clinic", "keyword", "completed", 0.0001m, true, null, null, noon.AddMinutes(2)),
            Row("dental-clinic", "keyword", "failed", 0.0010m, false, null, null, noon.AddMinutes(3), "model-unavailable"),
            Row("accounting-firm", "keyword", "cancelled", 0m, false, null, null, noon.AddMinutes(4), idsRemoved: null),
            Row("dental-clinic", "keyword", "completed", 0.0010m, false, 300, 1000, noon.AddDays(-2), idsRemoved: 3),
        ],
        [new QuotaDay(DateOnly.FromDateTime(noon.UtcDateTime).AddDays(-1), 5000, 1000)],
        [new RejectionDay(DateOnly.FromDateTime(noon.UtcDateTime).AddDays(-1), "busy", 3)]);
    }

    private static async Task<long> FlushedAnswersAsync(AdminFactory factory)
    {
        await using var dataSource = Database.CreateDataSource(factory.ConnectionString);
        var report = await UsageStore.UsageReportAsync(dataSource, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), DateOnly.FromDateTime(DateTime.UtcNow));
        return report.Sum(r => r.Answers);
    }

    /// <summary>The API with the admin settings, JwtBearer validating against the test key, and rows seeded before startup.</summary>
    [Fact]
    public async Task Stream_test_is_not_mapped_unless_turned_on()
    {
        await using var factory = await StartAsync();
        var http = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(http, "/api/admin/stream-test?seconds=10", _tokens.Admin()));
    }

    [Fact]
    public async Task Stream_test_is_admin_only_and_checks_seconds()
    {
        await using var factory = await StartAsync(streamTest: true);
        var http = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(http, "/api/admin/stream-test?seconds=10", null));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(http, "/api/admin/stream-test?seconds=10", _tokens.Issue(roles: [])));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(http, "/api/admin/stream-test?seconds=0", _tokens.Admin()));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(http, "/api/admin/stream-test?seconds=121", _tokens.Admin()));
    }

    [Fact]
    public async Task Stream_test_sends_a_comment_every_5_seconds_then_every_minute_up_to_5_minutes()
    {
        var time = new FakeTimeProvider(UsageLedgerTests.Noon());
        await using var factory = await StartAsync(streamTest: true, time: time);
        var http = factory.CreateClient();

        using var response = await http.SendAsync(Get("/api/admin/stream-test?seconds=10", _tokens.Admin()), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var reader = Task.Run(async () =>
        {
            using var stream = new StreamReader(await response.Content.ReadAsStreamAsync());
            while (await stream.ReadLineAsync() is { } line)
            {
                lines.Enqueue(line);
            }
        });

        // Five seconds of fake time at a time, until the stream ends (6 minutes at most).
        for (var i = 0; i < 72 && !reader.IsCompleted; i++)
        {
            await Task.Delay(20);
            time.Advance(TimeSpan.FromSeconds(5));
        }

        await reader.WaitAsync(TimeSpan.FromSeconds(10));
        var sent = lines.Where(l => l.Length > 0).ToList();
        Assert.Equal(
            [": start", ": 5s", ": 10s", ": 70s", ": 130s", ": 190s", ": 250s", "event: done", "data: {\"seconds\":250}"], sent);
        // Nothing but heartbeats: no answer, no usage row.
        Assert.Empty(await UsageRowsAsync(factory));
    }

    private sealed class AdminFactory(TestTokens tokens, UsageFlush? seed, bool streamTest = false) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Admin:TenantId"] = TestTokens.TenantId,
            ["Admin:ApiClientId"] = TestTokens.ApiClientId,
            ["Admin:ObjectId"] = TestTokens.AdminObjectId,
            ["Admin:StreamTest"] = streamTest ? "true" : "false",
            ["Proxy:TrustForwardedHeaders"] = "true",
        };

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            if (seed is not null)
            {
                await using var dataSource = Database.CreateDataSource(ConnectionString);
                await UsageStore.FlushAsync(dataSource, seed);
            }
        }

        protected override void ReplaceServices(IServiceCollection services) =>
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // The test key stands in for the tenant's published keys; nothing reaches the network.
                var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                configuration.SigningKeys.Add(tokens.SigningKey);
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
    }
}
