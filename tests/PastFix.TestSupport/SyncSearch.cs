using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>
/// Synchronous search for the existing core tests. Their embedders (<see cref="FakeEmbedder"/>,
/// <see cref="CachedQueryEmbedder"/>) return completed tasks, so waiting here never blocks, and errors come out
/// unwrapped, as <c>GetResult</c> rethrows the original exception. Production code and new tests await instead.
/// </summary>
public static class SyncSearch
{
    public static IReadOnlyList<RunbookHit> SearchRunbooks(
        this KnowledgeBase kb, string? clientId, string query, int maxResults = KnowledgeBase.DefaultMaxResults) =>
        kb.SearchRunbooksAsync(clientId, query, maxResults).GetAwaiter().GetResult();

    public static IReadOnlyList<TicketHit> FindSimilarTickets(
        this KnowledgeBase kb, string? clientId, string description, int maxResults = KnowledgeBase.DefaultMaxResults) =>
        kb.FindSimilarTicketsAsync(clientId, description, maxResults).GetAwaiter().GetResult();

    public static IReadOnlyList<(T Item, double Score)> Search<T>(this HybridIndex<T> index, string query, int maxResults) =>
        index.SearchAsync(query, maxResults).GetAwaiter().GetResult();
}
