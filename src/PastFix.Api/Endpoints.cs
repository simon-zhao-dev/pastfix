using PastFix.Core;

namespace PastFix.Api;

/// <summary>
/// The HTTP surface. Every route under /api/clients/{clientId} goes through the core library's
/// client guard, so a request can only ever see one client's data.
/// </summary>
public static class Endpoints
{
    public static IEndpointRouteBuilder MapPastFixEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // In memory only: health never touches the database, so polling it never wakes Neon.
        api.MapGet("/health", (SearchModes modes, SearchStatus status, AnswerAvailability answers, AnswerPauses pauses, QuotaGuard quota, TurnstileOptions turnstile) =>
        {
            var pause = quota.Current() ?? pauses.Current();
            return Results.Ok(new HealthResponse("ok", modes.For(null).Clients.Count, Name(status.Mode), status.EmbeddingModel,
                modes.Available.Select(Name).ToList(), answers.Enabled && pause is null, pause?.Until, pause?.Reason, turnstile.Enabled));
        })
        .Produces<HealthResponse>();

        api.MapGet("/clients", (SearchModes modes) => Results.Ok(modes.For(null).Clients))
            .Produces<IReadOnlyList<ClientInfo>>();

        // The soft quota guard stops every search and lookup before the handler runs (plan 6.3).
        var client = api.MapGroup("/clients/{clientId}");
        client.AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<QuotaGuard>().Reject(context.HttpContext) ?? await next(context));

        client.MapGet("/runbooks/search", async (HttpContext http, SearchModes modes, RateLimits limits, string clientId, string? q, int? max, string? mode, CancellationToken ct) =>
            BadQuery(q) ?? BadMode(mode, out var requested) ?? HybridLimit(http, modes, limits, requested)
            ?? Results.Ok(await modes.For(requested).SearchRunbooksAsync(clientId, q!, max ?? KnowledgeBase.DefaultMaxResults, ct)))
            .Produces<IReadOnlyList<RunbookHit>>().ProducesProblem(400).ProducesProblem(429).ProducesProblem(503);

        client.MapGet("/runbooks/{runbookId}", (SearchModes modes, string clientId, string runbookId, string? section) =>
            Results.Ok(modes.For(null).GetRunbookSection(clientId, runbookId, section)))
            .Produces<SectionResult>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        client.MapGet("/tickets/search", async (HttpContext http, SearchModes modes, RateLimits limits, string clientId, string? q, int? max, string? mode, CancellationToken ct) =>
            BadQuery(q) ?? BadMode(mode, out var requested) ?? HybridLimit(http, modes, limits, requested)
            ?? Results.Ok(await modes.For(requested).FindSimilarTicketsAsync(clientId, q!, max ?? KnowledgeBase.DefaultMaxResults, ct)))
            .Produces<IReadOnlyList<TicketHit>>().ProducesProblem(400).ProducesProblem(429).ProducesProblem(503);

        client.MapGet("/tickets/{ticketId}", (SearchModes modes, string clientId, string ticketId) =>
            Results.Ok(modes.For(null).GetTicket(clientId, ticketId)))
            .Produces<Ticket>().ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);

        return app;
    }

    /// <summary>The longest query accepted. Longer text is not a search, and in hybrid mode it would all be embedded.</summary>
    public const int MaxQueryLength = 1000;

    // Null when the query is fine, so q is set wherever the search runs.
    private static IResult? BadQuery(string? q) =>
        string.IsNullOrWhiteSpace(q) ? Problem("The query parameter 'q' is required.")
        : q.Length > MaxQueryLength ? Problem($"The query parameter 'q' can be at most {MaxQueryLength} characters.")
        : null;

    // Null unless this is a hybrid search and the visitor has used up their hourly hybrid allowance. Hybrid on a
    // keyword-only server is left to the 400 from modes.For.
    private static IResult? HybridLimit(HttpContext http, SearchModes modes, RateLimits limits, SearchMode? requested) =>
        (requested ?? modes.Default) == SearchMode.Hybrid && modes.Available.Contains(SearchMode.Hybrid)
            ? limits.HitHybridLimit(http)
            : null;

    private static string Name(SearchMode mode) => mode.ToString().ToLowerInvariant();

    // Null when the mode is absent or one of the two names; absent means the server's default.
    private static IResult? BadMode(string? mode, out SearchMode? requested) =>
        SearchModes.TryParseRequested(mode, out requested)
            ? null
            : Problem($"The query parameter 'mode' is '{mode}'. Use 'keyword' or 'hybrid'.");

    private static IResult Problem(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest);
}

/// <summary>
/// SearchMode is the default mode; SearchModes lists every mode a request can choose. EmbeddingModel is null in
/// keyword mode. Answers is false when the server has no chat model or no OpenRouter key, or while answers are paused.
/// PauseReason says why they are paused (daily-cap, daily-quota, update-pending, database-paused or state-unwritable; null
/// when they aren't; a client should treat an unknown value as a generic pause), and
/// Challenge is true when answers need a Turnstile token (the browser then shows the widget). PausedUntil when the pause ends (00:00 UTC for the daily cap; null when not known).
/// </summary>
public sealed record HealthResponse(
    string Status, int Clients, string SearchMode, string? EmbeddingModel, IReadOnlyList<string> SearchModes, bool Answers,
    DateTimeOffset? PausedUntil, string? PauseReason, bool Challenge);
