using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PastFix.Assistant;
using PastFix.Embeddings;

namespace PastFix.Api;

/// <summary>
/// Whether this server can answer, and with which chat model. Answers need <c>OpenRouter:ChatModel</c> (one of
/// <see cref="ChatModels.All"/>) and <c>OpenRouter:ApiKey</c>. Without them the API still starts and searches; only
/// answers are refused. An unknown model name is a configuration error that stops startup.
/// </summary>
/// <param name="Unavailable">Why answers are off, for the operator (the startup log); null when they are on.</param>
public sealed record AnswerAvailability(ChatModel? Model, string? Unavailable)
{
    public bool Enabled => Model is not null && Unavailable is null;

    /// <summary>
    /// What a visitor is told when answers are off. It names no setting: <see cref="Unavailable"/>, with the specifics,
    /// goes to the startup log line only.
    /// </summary>
    public const string PublicDetail = "Answers are not configured on this server. Search works.";

    public static AnswerAvailability EnabledWith(ChatModel model) => new(model, null);

    public static AnswerAvailability From(IConfiguration config)
    {
        var name = config[$"{OpenRouterOptions.SectionName}:{nameof(OpenRouterOptions.ChatModel)}"];
        if (string.IsNullOrWhiteSpace(name))
        {
            return new AnswerAvailability(null,
                "Answers are off on this server: OpenRouter:ChatModel is not set. Set it, and OpenRouter:ApiKey, then restart the API.");
        }

        var model = ChatModels.ForName(name);
        var key = config[$"{OpenRouterOptions.SectionName}:{nameof(OpenRouterOptions.ApiKey)}"];
        return string.IsNullOrWhiteSpace(key)
            ? new AnswerAvailability(model,
                "Answers need OpenRouter:ApiKey, which is not set on this server. Set the key (user-secrets locally, an "
                + "environment variable elsewhere, the app setting OpenRouter__ApiKey on App Service) and restart the API. "
                + "Search works without it.")
            : EnabledWith(model);
    }
}

/// <summary>The body of POST /api/clients/{clientId}/answers. <paramref name="Mode"/> is optional: the server's default.</summary>
public sealed record AnswerRequest(string? Question, string? Mode);

/// <summary>
/// POST /api/clients/{clientId}/answers: a grounded answer streamed as server-sent events (see <see cref="AnswerEvent"/>).
/// Everything that can fail with a problem response happens before the stream starts; once it has started, failures
/// arrive as an <c>error</c> event.
/// </summary>
public static class AnswerEndpoints
{
    /// <summary>
    /// Registers the answer services. The real <see cref="OpenRouterChatClient"/> is only built when answers are
    /// enabled and a request needs it; tests replace <see cref="IChatClient"/> and <see cref="AnswerAvailability"/>.
    /// </summary>
    public static IServiceCollection AddAnswers(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(sp => AnswerAvailability.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(AnswerSettings.Preregistered);
        // The ledger keeps usage in the state file and writes it to the database only when that is awake or at a flush.
        services.AddSingleton<UsageLedger>();
        services.AddSingleton<IAnswerUsageRecorder>(sp => sp.GetRequiredService<UsageLedger>());
        services.AddSingleton<DailyCap>();
        services.AddSingleton<AnswerPauses>();
        services.AddHostedService<UsageFlusher>();

        services.AddHttpClient(nameof(OpenRouterChatClient));
        services.AddSingleton<IChatClient>(sp =>
        {
            var model = EnabledModel(sp);
            var options = sp.GetRequiredService<IConfiguration>().GetSection(OpenRouterOptions.SectionName).Get<OpenRouterOptions>()
                ?? new OpenRouterOptions();
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(OpenRouterChatClient));
            return new OpenRouterChatClient(http, options, model, sp.GetRequiredService<AnswerSettings>());
        });
        services.AddSingleton(sp => new AnswerService(
            sp.GetRequiredService<IChatClient>(),
            EnabledModel(sp),
            sp.GetRequiredService<AnswerSettings>(),
            sp.GetRequiredService<IAnswerUsageRecorder>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AnswerService>>()));
        return services;
    }

    public static IEndpointRouteBuilder MapAnswerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/clients/{clientId}/answers", async (
            HttpContext http, SearchModes modes, AnswerAvailability availability, AnswerPauses pauses, DailyCap cap,
            RateLimits limits, QuotaGuard quota, TurnstileOptions turnstile, TurnstileVerifier verifier, TimeProvider time, string clientId, AnswerRequest? body) =>
        {
            // 1. The body.
            var badMode = BadMode(body?.Mode, out var requested);
            if ((BadQuestion(body?.Question) ?? badMode) is { } bad)
            {
                return bad;
            }

            // 2. Answers off, an update pending, or the database unreachable at startup. (The daily cap comes later.)
            if (!availability.Enabled)
            {
                return Results.Problem(detail: AnswerAvailability.PublicDetail, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            if (pauses.Current() is { Reason: not PauseReasons.DailyCap } paused)
            {
                return AnswerPauses.Problem(http, paused, time);
            }

            // 3. The client guard, before the mode is even looked at; retrieval runs it again on the chosen base.
            modes.For(SearchMode.Keyword).GetClient(clientId);

            // The mode's knowledge base: hybrid on a keyword server is a 400, so it comes before the limits.
            var knowledgeBase = modes.For(requested);

            // 4. The soft quota guard, so a rejection here doesn't spend the visitor's allowance.
            if (quota.Reject(http) is { } resting)
            {
                return resting;
            }

            // 5. The Turnstile token: a failed one spends no allowance, and a missing one makes no outbound call.
            if (await TurnstileSetup.CheckAsync(http, turnstile, verifier, limits.Rejections) is { } challenge)
            {
                return challenge;
            }

            // 6. The visitor's hourly allowance, then 7. a free answer slot. Only requests that passed every check above
            // use them.
            if (limits.HitAnswerLimit(http, out var allowance) is { } limited)
            {
                return limited;
            }

            // Turned away or failed before the stream starts: the visitor gets the answer back.
            if (limits.TryEnterAnswer(http, out var busy) is not { } slot)
            {
                allowance!.Refund();
                return busy!;
            }

            // Freed when the response ends, whatever way it ends.
            http.Response.OnCompleted(() =>
            {
                slot.Release();
                return Task.CompletedTask;
            });

            // 8. The daily model cap: today's spend (from the state file at startup) plus every running answer's reserve.
            if (cap.TryReserve() is not { } reservation)
            {
                // Freed now, not when the response has ended: OnCompleted runs after the client has the 429/503, so a
                // retry sent at once would find the slot still taken. Releasing twice is harmless.
                slot.Release();
                allowance!.Refund();
                limits.Rejections.Count(RejectionReasons.DailyCap);
                return AnswerPauses.Problem(http, new Pause(PauseReasons.DailyCap, cap.NextReset, AnswerPauses.DailyCapDetail), time);
            }

            http.Response.OnCompleted(() =>
            {
                reservation.Release();
                return Task.CompletedTask;
            });

            // 9. Retrieval and the usage start (held in memory by the ledger).
            var answers = http.RequestServices.GetRequiredService<AnswerService>();
            var mode = (requested ?? modes.Default).ToString().ToLowerInvariant();
            PreparedAnswer prepared;
            try
            {
                prepared = await answers.PrepareAsync(knowledgeBase, mode, clientId, body!.Question!, http.RequestAborted);
            }
            catch
            {
                // As above: the error response goes out before OnCompleted, so free the slot and the reserve first.
                slot.Release();
                reservation.Release();
                allowance!.Refund();
                throw;
            }

            // If the browser leaves before the stream runs, the stream's own cleanup never happens; this does it.
            http.Response.OnCompleted(() => answers.AbandonAsync(prepared));

            // The stream, which always ends with done or error and finishes the usage row.
            return TypedResults.ServerSentEvents(Items(answers.StreamAsync(prepared, http.RequestAborted)));
        })
        // The handler returns IResult, so the document is told what the stream carries: the AnswerEvent union.
        .Accepts<AnswerRequest>("application/json")
        .Produces<AnswerEvent>(StatusCodes.Status200OK, "text/event-stream")
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status429TooManyRequests)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static ChatModel EnabledModel(IServiceProvider services)
    {
        var availability = services.GetRequiredService<AnswerAvailability>();
        return availability.Enabled
            ? availability.Model!
            : throw new AnswersUnavailableException(AnswerAvailability.PublicDetail);
    }

    // The event name is the type name. The data is typed as the base record, so the JSON carries "type". The last event
    // (done or error) is held until the answer's stream has ended, which is when the usage ledger has written the row to
    // the state file: a finished answer is on disk before the browser hears it is done (plan 3.5).
    private static async IAsyncEnumerable<SseItem<AnswerEvent>> Items(
        IAsyncEnumerable<AnswerEvent> events, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        AnswerEvent? last = null;
        await foreach (var e in events.WithCancellation(cancellationToken))
        {
            if (e is DoneEvent or ErrorEvent)
            {
                last = e;
                continue;
            }

            yield return new SseItem<AnswerEvent>(e, e.EventName);
        }

        if (last is not null)
        {
            yield return new SseItem<AnswerEvent>(last, last.EventName);
        }
    }

    private static IResult? BadQuestion(string? question) =>
        string.IsNullOrWhiteSpace(question) ? Problem("The field 'question' is required.")
        : question.Length > AnswerService.MaxQuestionLength
            ? Problem($"The question can be at most {AnswerService.MaxQuestionLength} characters.")
        : null;

    // Absent means the server's default. Only the two names count, so "1" or "keyword,hybrid" is not a mode.
    private static IResult? BadMode(string? mode, out SearchMode? requested) =>
        SearchModes.TryParseRequested(mode, out requested)
            ? null
            : Problem($"The field 'mode' is '{mode}'. Use 'keyword' or 'hybrid', or leave it out for the server's default.");

    private static IResult Problem(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest);
}
