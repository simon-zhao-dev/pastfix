using System.Text.RegularExpressions;

namespace PastFix.Core;

/// <summary>How many sources of each kind an answer is built from.</summary>
public sealed record RetrievalLimits(int Runbooks = 4, int Tickets = 4, int ExactTickets = 2);

/// <summary>The sources for one answer, and the client (as the guard knows it) they all belong to.</summary>
public sealed record RetrievedSources(ClientInfo Client, IReadOnlyList<Source> Sources);

public sealed partial class KnowledgeBase
{
    /// <summary>
    /// Collects the full runbook sections and tickets an answer can cite, from one client only. The client guard runs
    /// first. Order: ranked runbook sections, ranked tickets, then tickets named by ID in the question (this client's
    /// only; unknown IDs are ignored). A source that appears twice is kept once, at its first position.
    /// </summary>
    public async Task<RetrievedSources> RetrieveAsync(
        string? clientId, string question, RetrievalLimits limits, CancellationToken cancellationToken = default)
    {
        var client = GetClient(clientId);

        // Both searches run at once, so hybrid mode waits for one embedding call, not two.
        var runbookSearch = client.RunbookIndex.SearchAsync(question, limits.Runbooks, cancellationToken);
        var ticketSearch = client.TicketIndex.SearchAsync(question, limits.Tickets, cancellationToken);
        await Task.WhenAll(runbookSearch, ticketSearch);

        var sources = new List<Source>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(Source source)
        {
            if (seen.Add(source.Id))
            {
                sources.Add(source);
            }
        }

        foreach (var result in runbookSearch.Result)
        {
            Add(Source.From(result.Item.Runbook, result.Item.Section));
        }

        foreach (var result in ticketSearch.Result)
        {
            Add(Source.From(result.Item));
        }

        var named = TicketIdPattern().Matches(question)
            .Select(m => client.Tickets.FirstOrDefault(
                t => string.Equals(t.TicketId, m.Value, StringComparison.OrdinalIgnoreCase)))
            .OfType<Ticket>()
            .DistinctBy(t => t.TicketId)
            .Take(Math.Max(limits.ExactTickets, 0));
        foreach (var ticket in named)
        {
            Add(Source.From(ticket));
        }

        return new RetrievedSources(client.Info, sources);
    }

    [GeneratedRegex(@"\b[A-Za-z]{2,4}-\d{3,6}\b")]
    private static partial Regex TicketIdPattern();
}
