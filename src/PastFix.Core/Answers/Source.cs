namespace PastFix.Core;

/// <summary>Whether a source is a runbook section or a past ticket.</summary>
public enum SourceKind
{
    Runbook,
    Ticket
}

/// <summary>
/// One document handed to the model to answer from, in full (search results only carry an excerpt).
/// <paramref name="Id"/> is what an answer cites: <c>runbook-id#section-slug</c> or the ticket ID, unique within a client.
/// <paramref name="Text"/> is the whole section for a runbook, or "Problem: &lt;description&gt;\nResolution: &lt;resolution&gt;"
/// for a ticket. <paramref name="Title"/> is the runbook's or ticket's title. The fields that don't apply to the kind are null.
/// </summary>
public sealed record Source(
    string Id,
    SourceKind Kind,
    string Title,
    string? Heading,
    string Text,
    string? RunbookId,
    string? SectionSlug,
    string? TicketId,
    string? Opened,
    string? Category)
{
    public static string IdFor(Runbook runbook, RunbookSection section) => $"{runbook.Id}#{section.Slug}";

    public static string IdFor(Ticket ticket) => ticket.TicketId;

    internal static Source From(Runbook runbook, RunbookSection section) =>
        new(IdFor(runbook, section), SourceKind.Runbook, runbook.Title, section.Heading, section.Text,
            runbook.Id, section.Slug, null, null, null);

    internal static Source From(Ticket ticket) =>
        new(IdFor(ticket), SourceKind.Ticket, ticket.Title, null,
            $"Problem: {ticket.Description}\nResolution: {ticket.Resolution}",
            null, null, ticket.TicketId, ticket.Opened, ticket.Category);
}
