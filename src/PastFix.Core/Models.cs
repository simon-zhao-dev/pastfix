namespace PastFix.Core;

/// <summary>One MSP client, as listed in data/clients.json.</summary>
public sealed record ClientInfo(string Id, string Name, string? Description);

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

/// <summary>A runbook section returned by search_runbooks.</summary>
public sealed record RunbookHit(
    string RunbookId,
    string Title,
    string Section,
    string Excerpt,
    string Path,
    double Score);

/// <summary>A past ticket returned by find_similar_tickets.</summary>
public sealed record TicketHit(
    string TicketId,
    string Title,
    string Opened,
    string Category,
    string Description,
    string Resolution,
    double Score);

/// <summary>Full text returned by get_runbook_section.</summary>
public sealed record SectionResult(
    string RunbookId,
    string Title,
    string? Section,
    string Text,
    string Path);

/// <summary>
/// Thrown when a request names no client, an unknown client, or an invalid runbook ID.
/// The message is safe to show to the AI assistant.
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
/// The message is safe to show to the AI assistant.
/// </summary>
public sealed class SearchUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);
