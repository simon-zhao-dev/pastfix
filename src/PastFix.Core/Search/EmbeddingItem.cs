namespace PastFix.Core.Search;

/// <summary>
/// A runbook section or ticket, as the text that gets embedded. This is the only place that decides that text,
/// so the stored vectors and the running server can't disagree about it.
/// The ID is for messages and for breaking ties; it never decides which client something belongs to.
/// </summary>
public sealed record EmbeddingItem(string Id, string Text)
{
    // Unlike the BM25 text, nothing is repeated here: repetition is a keyword boost, not a meaning.
    // Tags and category are left out because they are bare keywords, which BM25 already covers.
    public static EmbeddingItem For(Runbook runbook, RunbookSection section) =>
        new($"runbook:{runbook.Id}#{section.Slug}", Lines(runbook.Title, section.Heading, section.Text));

    public static EmbeddingItem For(Ticket ticket) =>
        new($"ticket:{ticket.TicketId}", Lines(ticket.Title, ticket.Description, ticket.Resolution));

    /// <summary>A search query. Only test questions are stored; the server embeds queries as they come.</summary>
    public static EmbeddingItem ForQuery(string query) => new(query, query);

    // The runbook parser uses the operating system's line breaks. Without this, every vector would look
    // out of date on Windows.
    private static string Lines(params string[] parts) => string.Join('\n', parts).Replace("\r\n", "\n");
}
