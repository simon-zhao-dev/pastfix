using System.Net;
using Microsoft.AspNetCore.Http;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace PastFix.Api.Tests;

/// <summary>
/// Forwarded headers, the visitor key, size limits, security headers and CORS. The size limits are Kestrel's, so those
/// tests run on a real Kestrel port; the others use the in-memory server and a probe route that shows the visitor key.
/// </summary>
public class HostingTests
{
    private const string Probe = "/test/visitor";

    private static readonly Dictionary<string, string?> Trusting = new() { ["Proxy:TrustForwardedHeaders"] = "true" };

    private static async Task<string> KeyAsync(HttpClient http, string? forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Probe);
        if (forwardedFor is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        }

        var response = await http.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task Rightmost_forwarded_address_is_the_visitor()
    {
        await using var factory = new HostingFactory(Trusting);
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var first = await KeyAsync(http, "1.1.1.1, 2.2.2.2");
        Assert.Equal(first, await KeyAsync(http, "9.9.9.9, 2.2.2.2"));
        Assert.NotEqual(first, await KeyAsync(http, "1.1.1.1, 3.3.3.3"));
    }

    [Fact]
    public async Task Forwarded_headers_are_ignored_unless_trusted()
    {
        await using var factory = new HostingFactory(new());
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var plain = await KeyAsync(http, null);
        Assert.Equal(plain, await KeyAsync(http, "1.1.1.1, 2.2.2.2"));
        Assert.Equal(plain, await KeyAsync(http, "3.3.3.3"));
    }

    [Fact]
    public async Task Platform_forwarded_headers_switch_is_ignored()
    {
        // The platform sets this for .NET; with Proxy:TrustForwardedHeaders off it must still change nothing.
        await using var factory = new HostingFactory(new()
        {
            ["FORWARDEDHEADERS_ENABLED"] = "true",
            ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true"
        });
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var plain = await KeyAsync(http, null);
        Assert.Equal(plain, await KeyAsync(http, "1.1.1.1"));
        Assert.Equal(plain, await KeyAsync(http, "1.1.1.1, 2.2.2.2"));
    }

    [Fact]
    public void Ipv6_addresses_share_a_key_per_64()
    {
        var keys = new VisitorKey();

        Assert.Equal(keys.From(IPAddress.Parse("2001:db8:1:2::1")), keys.From(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd")));
        Assert.NotEqual(keys.From(IPAddress.Parse("2001:db8:1:2::1")), keys.From(IPAddress.Parse("2001:db8:1:3::1")));
        Assert.NotEqual(keys.From(IPAddress.Parse("1.2.3.4")), keys.From(IPAddress.Parse("1.2.3.5")));
        Assert.Equal(keys.From(IPAddress.Parse("1.2.3.4")), keys.From(IPAddress.Parse("::ffff:1.2.3.4")));
        Assert.NotEqual(keys.From(IPAddress.Parse("1.2.3.4")), new VisitorKey().From(IPAddress.Parse("1.2.3.4")));
    }

    [Fact]
    public async Task Ipv6_addresses_share_a_key_per_64_behind_the_proxy()
    {
        await using var factory = new HostingFactory(Trusting);
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        Assert.Equal(await KeyAsync(http, "2001:db8:1:2::1"), await KeyAsync(http, "2001:db8:1:2::ffff"));
        Assert.NotEqual(await KeyAsync(http, "2001:db8:1:2::1"), await KeyAsync(http, "2001:db8:1:9::1"));
    }

    [Fact]
    public async Task Body_over_16_KB_is_413()
    {
        await using var factory = new HostingFactory(new());
        await factory.InitializeAsync();
        factory.UseKestrel(0);
        using var http = factory.CreateClient();

        var small = await http.PostAsync("/api/clients/dental-clinic/answers", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.NotEqual(HttpStatusCode.RequestEntityTooLarge, small.StatusCode);

        var big = await http.PostAsync("/api/clients/dental-clinic/answers",
            new StringContent(new string('x', 17 * 1024), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
    }

    [Fact]
    public async Task Request_line_over_4_KB_is_414()
    {
        await using var factory = new HostingFactory(new());
        await factory.InitializeAsync();
        factory.UseKestrel(0);
        using var http = factory.CreateClient();

        var response = await http.GetAsync("/api/clients/dental-clinic/runbooks/search?q=" + new string('a', 5 * 1024));

        Assert.Equal(HttpStatusCode.RequestUriTooLong, response.StatusCode);
    }

    [Fact]
    public async Task Security_headers_are_on_every_response()
    {
        await using var factory = new HostingFactory(new());
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        foreach (var (url, status) in new[]
                 {
                     ("/api/health", HttpStatusCode.OK),
                     ("/api/clients/dental-clinic/tickets/NOPE-1", HttpStatusCode.NotFound),
                     ("/api/clients/no-such-client/tickets/DC-1042", HttpStatusCode.BadRequest),
                     ("/api/clients/dental-clinic/runbooks/search", HttpStatusCode.BadRequest),
                     ("/no/such/route", HttpStatusCode.NotFound)
                 })
        {
            var response = await http.GetAsync(url);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("nosniff", Single(response, "X-Content-Type-Options"));
            Assert.Equal("no-referrer", Single(response, "Referrer-Policy"));
            Assert.Equal("default-src 'none'; frame-ancestors 'none'", Single(response, "Content-Security-Policy"));
            Assert.Equal("max-age=31536000", Single(response, "Strict-Transport-Security"));
            Assert.False(response.Headers.Contains("Server"));
        }
    }

    [Fact]
    public async Task Cors_allows_only_the_configured_origin()
    {
        await using var factory = new HostingFactory(new() { ["Cors:Origins:0"] = "https://app.example" });
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        Assert.Equal("https://app.example", Single(await WithOrigin(http, "https://app.example"), "Access-Control-Allow-Origin"));
        Assert.False((await WithOrigin(http, "https://evil.example")).Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False((await WithOrigin(http, "http://localhost:4200")).Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Cors_allows_the_authorization_header()
    {
        await using var factory = new HostingFactory(new() { ["Cors:Origins:0"] = "https://app.example" });
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/clients/dental-clinic/answers");
        request.Headers.Add("Origin", "https://app.example");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "authorization, content-type, x-turnstile-token");
        var response = await http.SendAsync(request);

        Assert.True(response.IsSuccessStatusCode);
        var allowed = Single(response, "Access-Control-Allow-Headers").ToLowerInvariant();
        Assert.Contains("authorization", allowed);
        Assert.Contains("content-type", allowed);
        Assert.Contains("x-turnstile-token", allowed);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task Cors_exposes_retry_after()
    {
        await using var factory = new HostingFactory(new() { ["Cors:Origins:0"] = "https://app.example" });
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var response = await WithOrigin(http, "https://app.example");

        Assert.Equal("Retry-After", Single(response, "Access-Control-Expose-Headers"));
    }

    private static async Task<HttpResponseMessage> WithOrigin(HttpClient http, string origin)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("Origin", origin);
        return await http.SendAsync(request);
    }

    private static string Single(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    /// <summary>The API with a probe route that answers with the request's visitor key.</summary>
    private sealed class HostingFactory(Dictionary<string, string?> settings) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => settings;

        protected override void ReplaceServices(IServiceCollection services) =>
            services.AddSingleton<IStartupFilter>(new ProbeFilter());
    }

    // Runs after the app's own pipeline, so the probe sees the request as the forwarded-headers middleware left it.
    private sealed class ProbeFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Map(Probe, branch => branch.Run(context =>
                context.Response.WriteAsync(context.RequestServices.GetRequiredService<VisitorKey>().For(context))));
        };
    }
}
