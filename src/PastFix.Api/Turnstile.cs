using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PastFix.Api;

/// <summary>
/// <c>Turnstile:*</c> (plan 6.8). Off by default, so local dev, CI and the tests need no Cloudflare key; Bicep turns it
/// on in production and <c>Turnstile__SecretKey</c> is set by hand.
/// </summary>
public sealed class TurnstileOptions
{
    public const string SectionName = "Turnstile";

    /// <summary>The header the browser sends the widget's token in.</summary>
    public const string HeaderName = "X-Turnstile-Token";

    /// <summary>Cloudflare's limit on a token's length.</summary>
    public const int MaxTokenLength = 2048;

    public const string HttpClientName = "Turnstile";
    public const string SiteVerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    public bool Enabled { get; init; }
    public string? SecretKey { get; init; }

    /// <summary>The host the widget runs on; a token issued for another host is refused.</summary>
    public string? Hostname { get; init; }

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>What Cloudflare said about a token. <see cref="Unavailable"/> is "could not be asked": it fails closed.</summary>
public enum TurnstileOutcome { Passed, Failed, Unavailable }

public sealed record TurnstileResult(TurnstileOutcome Outcome, string? Reason = null)
{
    public static readonly TurnstileResult Passed = new(TurnstileOutcome.Passed);
    public static TurnstileResult Failed(string reason) => new(TurnstileOutcome.Failed, reason);
    public static TurnstileResult Unavailable(string reason) => new(TurnstileOutcome.Unavailable, reason);
}

/// <summary>
/// Checks a Turnstile token with Cloudflare's siteverify. Sends the secret, the token and an idempotency key, and
/// never the visitor's address. The token is never logged.
/// </summary>
public sealed partial class TurnstileVerifier(IHttpClientFactory clients, TurnstileOptions options, ILogger<TurnstileVerifier> logger)
{
    public async Task<TurnstileResult> VerifyAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.SecretKey) || string.IsNullOrWhiteSpace(options.Hostname))
        {
            LogMisconfigured(logger);
            return TurnstileResult.Unavailable("not-configured");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            var http = clients.CreateClient(TurnstileOptions.HttpClientName);
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["secret"] = options.SecretKey,
                ["response"] = token,
                ["idempotency_key"] = Guid.NewGuid().ToString(),
            });
            using var response = await http.PostAsync(TurnstileOptions.SiteVerifyUrl, form, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                LogUnreachable(logger, (int)response.StatusCode);
                return TurnstileResult.Unavailable("http-" + (int)response.StatusCode);
            }

            var body = await response.Content.ReadFromJsonAsync<SiteVerifyResponse>(timeout.Token);
            if (body is null)
            {
                return TurnstileResult.Unavailable("unreadable");
            }

            if (!body.Success)
            {
                var codes = body.ErrorCodes is { Length: > 0 } c ? string.Join(',', c) : "rejected";
                LogRejected(logger, codes);
                return TurnstileResult.Failed(codes);
            }

            return string.Equals(body.Hostname, options.Hostname, StringComparison.OrdinalIgnoreCase)
                ? TurnstileResult.Passed
                : TurnstileResult.Failed("wrong-hostname");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnreachable(logger, 0);
            return TurnstileResult.Unavailable("timeout");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException)
        {
            LogUnreachable(logger, 0);
            return TurnstileResult.Unavailable("unreachable");
        }
    }

    [LoggerMessage(EventId = 1, EventName = "TurnstileUnreachable", Level = LogLevel.Warning,
        Message = "Cloudflare's Turnstile check could not be completed (status {Status}); answers fail closed")]
    private static partial void LogUnreachable(ILogger logger, int status);

    [LoggerMessage(EventId = 2, EventName = "TurnstileRejected", Level = LogLevel.Information,
        Message = "Turnstile refused a token: {Codes}")]
    private static partial void LogRejected(ILogger logger, string codes);

    [LoggerMessage(EventId = 3, EventName = "TurnstileMisconfigured", Level = LogLevel.Error,
        Message = "Turnstile is enabled but Turnstile:SecretKey or Turnstile:Hostname is not set; answers fail closed")]
    private static partial void LogMisconfigured(ILogger logger);

    private sealed record SiteVerifyResponse(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("hostname")] string? Hostname,
        [property: JsonPropertyName("error-codes")] string[]? ErrorCodes);
}

public static class TurnstileSetup
{
    public static IServiceCollection AddTurnstile(this IServiceCollection services)
    {
        services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection(TurnstileOptions.SectionName).Get<TurnstileOptions>()
            ?? new TurnstileOptions());
        services.AddHttpClient(TurnstileOptions.HttpClientName);
        services.AddSingleton<TurnstileVerifier>();
        return services;
    }

    /// <summary>
    /// The answer route's step 5 (plan 6.2): null when answers may go on (Turnstile off, or the token passed), else
    /// the problem to return. A missing token is refused without calling Cloudflare.
    /// </summary>
    public static async Task<IResult?> CheckAsync(HttpContext http, TurnstileOptions options, TurnstileVerifier verifier, RejectionCounter rejections)
    {
        if (!options.Enabled)
        {
            return null;
        }

        var token = http.Request.Headers[TurnstileOptions.HeaderName].ToString().Trim();
        if (token.Length > TurnstileOptions.MaxTokenLength)
        {
            return Results.Problem(
                detail: $"The {TurnstileOptions.HeaderName} header can be at most {TurnstileOptions.MaxTokenLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        if (token.Length > 0)
        {
            var result = await verifier.VerifyAsync(token, http.RequestAborted);
            if (result.Outcome == TurnstileOutcome.Passed)
            {
                return null;
            }

            rejections.Count(RejectionReasons.Challenge);
            if (result.Outcome == TurnstileOutcome.Unavailable)
            {
                return Results.Problem(
                    type: RejectionReasons.TypeUri(RejectionReasons.ChallengeUnavailable), title: "The bot check is unavailable",
                    detail: "Answers are unavailable because the bot check can't be reached. Keyword search still works.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        }
        else
        {
            rejections.Count(RejectionReasons.Challenge);
        }

        return Results.Problem(
            type: RejectionReasons.TypeUri(RejectionReasons.Challenge), title: "Check needed",
            detail: "Please complete the check and ask again", statusCode: StatusCodes.Status403Forbidden);
    }
}
