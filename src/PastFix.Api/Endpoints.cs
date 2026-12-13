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

        api.MapGet("/health", (KnowledgeBase kb) =>
            Results.Ok(new HealthResponse("ok", kb.Clients.Count, SearchMode: "keyword")));

        api.MapGet("/clients", (KnowledgeBase kb) => Results.Ok(kb.Clients));

        var client = api.MapGroup("/clients/{clientId}");

        client.MapGet("/runbooks/search", async (KnowledgeBase kb, string clientId, string? q, int? max, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(q)
                ? MissingQuery()
                : Results.Ok(await kb.SearchRunbooksAsync(clientId, q, max ?? KnowledgeBase.DefaultMaxResults, ct)));

        client.MapGet("/runbooks/{runbookId}", (KnowledgeBase kb, string clientId, string runbookId, string? section) =>
            Results.Ok(kb.GetRunbookSection(clientId, runbookId, section)));

        client.MapGet("/tickets/search", async (KnowledgeBase kb, string clientId, string? q, int? max, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(q)
                ? MissingQuery()
                : Results.Ok(await kb.FindSimilarTicketsAsync(clientId, q, max ?? KnowledgeBase.DefaultMaxResults, ct)));

        client.MapGet("/tickets/{ticketId}", (KnowledgeBase kb, string clientId, string ticketId) =>
            Results.Ok(kb.GetTicket(clientId, ticketId)));

        return app;
    }

    private static IResult MissingQuery() =>
        Results.Problem(
            detail: "The query parameter 'q' is required.",
            statusCode: StatusCodes.Status400BadRequest);
}

public sealed record HealthResponse(string Status, int Clients, string SearchMode);
