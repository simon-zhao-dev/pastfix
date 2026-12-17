using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using PastFix.Api;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>Cloudflare Turnstile on the answer route (plan 6.8). Cloudflare is never called: siteverify is a fake handler.</summary>
public class TurnstileTests
{
    private const string Client = "dental-clinic";
    private const string Question = "How did we fix Outlook sync last time?";
    private const string Host = "app.example.test";

    private static ScriptedChatClient QuickChat() => new(Text("Recreate the profile [dc-1042]."), Usage(10, 5, 0.0001m), Finish("stop"));

    /// <summary>Stands in for siteverify: records each form it was sent and answers with <paramref name="reply"/>.</summary>
    private sealed class FakeSiteVerify(Func<Dictionary<string, string>, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<Dictionary<string, string>> Forms { get; } = [];
        public List<Uri?> Urls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var form = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
            lock (Forms)
            {
                Forms.Add(form);
                Urls.Add(request.RequestUri);
            }

            return reply(form);
        }
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };

    private static HttpResponseMessage Success(string hostname = Host) => Json(new { success = true, hostname });

    private static HttpResponseMessage Failure(string code) =>
        Json(new Dictionary<string, object> { ["success"] = false, ["error-codes"] = new[] { code } });

    private sealed class TurnstileFactory(FakeSiteVerify handler, bool enabled = true) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["Turnstile:Enabled"] = enabled ? "true" : "false",
            ["Turnstile:SecretKey"] = "test-secret",
            ["Turnstile:Hostname"] = Host,
        };

        protected override void ReplaceServices(IServiceCollection services) =>
            services.AddHttpClient(TurnstileOptions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
    }

    private static async Task<TurnstileFactory> StartAsync(FakeSiteVerify handler, bool enabled = true)
    {
        var factory = new TurnstileFactory(handler, enabled) { ScriptedChat = QuickChat() };
        await factory.InitializeAsync();
        return factory;
    }

    private static Task<HttpResponseMessage> AskAsync(HttpClient http, string? token, string client = Client)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(client)) { Content = JsonContent.Create(new { question = Question }) };
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(TurnstileOptions.HeaderName, token);
        }

        return http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static async Task<string> TypeAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString()!;

    [Fact]
    public async Task Answer_without_a_token_is_403_challenge_and_calls_nothing()
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("urn:pastfix:problem:challenge", await TypeAsync(response));
        Assert.Empty(cloudflare.Forms);
        Assert.Equal(1, factory.Services.GetRequiredService<RejectionCounter>().Today("challenge"));
    }

    [Fact]
    public async Task Valid_token_streams_an_answer()
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), "good-token");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = await SseReader.ReadAllAsync(response);
        Assert.Equal("done", events[^1].Event);
        var form = Assert.Single(cloudflare.Forms);
        Assert.Equal("test-secret", form["secret"]);
        Assert.Equal("good-token", form["response"]);
        Assert.False(string.IsNullOrEmpty(form["idempotency_key"]));
        Assert.Equal(new Uri(TurnstileOptions.SiteVerifyUrl), Assert.Single(cloudflare.Urls));
    }

    [Theory]
    [InlineData("invalid-input-response")]
    [InlineData("timeout-or-duplicate")]
    public async Task Invalid_or_duplicate_token_is_403_challenge(string code)
    {
        var cloudflare = new FakeSiteVerify(_ => Failure(code));
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), "bad-token");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("urn:pastfix:problem:challenge", await TypeAsync(response));
        Assert.Equal(1, factory.Services.GetRequiredService<RejectionCounter>().Today("challenge"));
        Assert.Empty(await UsageRowsAsync(factory));
    }

    [Fact]
    public async Task Wrong_hostname_is_403_challenge()
    {
        var cloudflare = new FakeSiteVerify(_ => Success("evil.example.test"));
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), "token");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("urn:pastfix:problem:challenge", await TypeAsync(response));
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("server-error")]
    public async Task Cloudflare_unreachable_is_503_and_search_still_works(string how)
    {
        var cloudflare = new FakeSiteVerify(_ => how == "unreachable"
            ? throw new HttpRequestException("no route to host")
            : new HttpResponseMessage(HttpStatusCode.BadGateway));
        await using var factory = await StartAsync(cloudflare);
        var http = factory.CreateClient();

        using var response = await AskAsync(http, "token");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("urn:pastfix:problem:challenge-unavailable", await TypeAsync(response));
        Assert.Contains("bot check", await response.Content.ReadAsStringAsync());
        using var search = await http.GetAsync($"/api/clients/{Client}/runbooks/search?q=outlook");
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
    }

    [Fact]
    public async Task Failed_token_spends_no_allowance()
    {
        var calls = 0;
        var cloudflare = new FakeSiteVerify(_ => ++calls == 1 ? Failure("invalid-input-response") : Success());
        await using var factory = await StartAsync(cloudflare);
        var http = factory.CreateClient();

        using (var failed = await AskAsync(http, "bad"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, failed.StatusCode);
        }

        using var ok = await AskAsync(http, "good");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        await SseReader.ReadAllAsync(ok);
    }

    [Fact]
    public async Task Siteverify_never_receives_the_visitor_address()
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare);
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(Client)) { Content = JsonContent.Create(new { question = Question }) };
        request.Headers.TryAddWithoutValidation(TurnstileOptions.HeaderName, "token");
        request.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.7");

        using var response = await factory.CreateClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await SseReader.ReadAllAsync(response);

        var form = Assert.Single(cloudflare.Forms);
        Assert.DoesNotContain("remoteip", form.Keys);
        Assert.DoesNotContain(form.Values, v => v.Contains("203.0.113.7"));
    }

    [Fact]
    public async Task Oversized_token_is_400_without_a_call()
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), new string('a', TurnstileOptions.MaxTokenLength + 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(cloudflare.Forms);
    }

    [Fact]
    public async Task Client_guard_runs_before_the_turnstile_call()
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare);

        using var response = await AskAsync(factory.CreateClient(), "token", client: "no-such-client");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(cloudflare.Forms);
    }

    [Fact]
    public async Task Disabled_turnstile_needs_no_token()
    {
        var cloudflare = new FakeSiteVerify(_ => Failure("should-not-be-called"));
        await using var factory = await StartAsync(cloudflare, enabled: false);

        using var response = await AskAsync(factory.CreateClient(), null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await SseReader.ReadAllAsync(response);
        Assert.Empty(cloudflare.Forms);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Health_says_whether_answers_need_a_check_without_calling_cloudflare(bool enabled)
    {
        var cloudflare = new FakeSiteVerify(_ => Success());
        await using var factory = await StartAsync(cloudflare, enabled);

        var health = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/health");

        Assert.Equal(enabled, health.GetProperty("challenge").GetBoolean());
        Assert.Empty(cloudflare.Forms);
    }
}
