namespace PastFix.Core;

/// <summary>One MSP client, as listed in data/clients.json.</summary>
public sealed record ClientInfo(string Id, string Name, string? Description);

/// <summary>
/// Everything stored for one client, in its original order: runbooks by file name, sections and tickets as written.
/// BM25 orders equal scores by that order, so wherever the data is read from must keep it.
/// <paramref name="Vectors"/> is only needed for hybrid search; it is checked when the knowledge base is built.
/// </summary>
public sealed record ClientData(
    ClientInfo Info,
    IReadOnlyList<Runbook> Runbooks,
    IReadOnlyList<Ticket> Tickets,
    Loading.EmbeddingCache? Vectors);

/// <summary>A "## " section of a runbook.</summary>
public sealed record RunbookSection(string Heading, string Slug, string Text);

/// <summary>A runbook file: front matter plus its sections.</summary>
public sealed record Runbook(
    string Id,
    string ClientId,
    string Title,
    IReadOnlyList<string> Tags,
    string? Updated,
    string RelativePath,
    IReadOnlyList<RunbookSection> Sections);

/// <summary>A past ticket from a client's tickets.csv.</summary>
public sealed record Ticket(
    string TicketId,
    string ClientId,
    string Opened,
    string Title,
    string Description,
    string Resolution,
    string Category);

/// <summary>A runbook section returned by runbook search.</summary>
public sealed record RunbookHit(
    string RunbookId,
    string Title,
    string Section,
    string Excerpt,
    string Path,
    double Score);

/// <summary>A past ticket returned by ticket search.</summary>
public sealed record TicketHit(
    string TicketId,
    string Title,
    string Opened,
    string Category,
    string Description,
    string Resolution,
    double Score);

/// <summary>The full text of a runbook, or of one of its sections.</summary>
public sealed record SectionResult(
    string RunbookId,
    string Title,
    string? Section,
    string Text,
    string Path);

/// <summary>
/// Thrown when a request names no client, an unknown client, or an invalid runbook ID.
/// The message is safe to show to API callers.
/// </summary>
public sealed class ClientAccessException(string message) : Exception(message);

/// <summary>Thrown when a lookup by exact ID finds nothing for that client.</summary>
public sealed class ItemNotFoundException(string message) : Exception(message);

/// <summary>
/// Thrown when the stored embeddings are missing, damaged or don't match the data.
/// The message says what is wrong and which command fixes it.
/// </summary>
public sealed class EmbeddingCacheException(string message) : Exception(message);

/// <summary>
/// Thrown when hybrid search can't run because the embedding service isn't available.
/// The message is safe to show to API callers.
/// </summary>
public sealed class SearchUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
