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

        api.MapGet("/health", (KnowledgeBase kb, SearchStatus status) =>
            Results.Ok(new HealthResponse("ok", kb.Clients.Count, status.Mode.ToString().ToLowerInvariant(), status.EmbeddingModel)));

        api.MapGet("/clients", (KnowledgeBase kb) => Results.Ok(kb.Clients));

        var client = api.MapGroup("/clients/{clientId}");

        client.MapGet("/runbooks/search", async (KnowledgeBase kb, string clientId, string? q, int? max, CancellationToken ct) =>
            BadQuery(q) ?? Results.Ok(await kb.SearchRunbooksAsync(clientId, q!, max ?? KnowledgeBase.DefaultMaxResults, ct)));

        client.MapGet("/runbooks/{runbookId}", (KnowledgeBase kb, string clientId, string runbookId, string? section) =>
            Results.Ok(kb.GetRunbookSection(clientId, runbookId, section)));

        client.MapGet("/tickets/search", async (KnowledgeBase kb, string clientId, string? q, int? max, CancellationToken ct) =>
            BadQuery(q) ?? Results.Ok(await kb.FindSimilarTicketsAsync(clientId, q!, max ?? KnowledgeBase.DefaultMaxResults, ct)));

        client.MapGet("/tickets/{ticketId}", (KnowledgeBase kb, string clientId, string ticketId) =>
            Results.Ok(kb.GetTicket(clientId, ticketId)));

        return app;
    }

    /// <summary>The longest query accepted. Longer text is not a search, and in hybrid mode it would all be embedded.</summary>
    public const int MaxQueryLength = 1000;

    // Null when the query is fine, so q is set wherever the search runs.
    private static IResult? BadQuery(string? q) =>
        string.IsNullOrWhiteSpace(q) ? Problem("The query parameter 'q' is required.")
        : q.Length > MaxQueryLength ? Problem($"The query parameter 'q' can be at most {MaxQueryLength} characters.")
        : null;

    private static IResult Problem(string detail) =>
        Results.Problem(detail: detail, statusCode: StatusCodes.Status400BadRequest);
}

/// <summary>EmbeddingModel is null in keyword mode.</summary>
public sealed record HealthResponse(string Status, int Clients, string SearchMode, string? EmbeddingModel);
