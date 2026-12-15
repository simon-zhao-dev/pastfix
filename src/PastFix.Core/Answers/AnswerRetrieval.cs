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

        // Both searches run at once. In hybrid mode each index embeds the question itself, so that is two embedding
        // calls, made in parallel: the wait is about one call's time, but two calls are made.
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

        // The cap counts distinct IDs named in the question, before the ones already ranked are skipped by Add. So an ID
        // that is also a ranked result still uses one of the ExactTickets slots and adds nothing new. That only keeps
        // the number of extra sources at or below the cap, and the limits are part of the frozen evaluation.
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
