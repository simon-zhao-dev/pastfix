using System.Text.RegularExpressions;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core;

/// <summary>
/// All clients' runbooks and tickets, loaded once at startup and partitioned by client.
/// Every query goes through <see cref="GetClient"/>, the client guard: no client ID, no results.
/// </summary>
public sealed partial class KnowledgeBase
{
    public const int DefaultMaxResults = 5;
    public const int MaxResultsLimit = 20;

    private readonly Dictionary<string, ClientPartition> _clients;

    private KnowledgeBase(Dictionary<string, ClientPartition> clients)
    {
        _clients = clients;
        Clients = clients.Values.Select(c => c.Info).OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ClientInfo> Clients { get; }

    /// <summary>
    /// Loads all clients from a data folder. Without <paramref name="hybrid"/>, search uses keywords only. With it,
    /// every client must have up-to-date stored vectors for <see cref="HybridSearchOptions.Measured"/>, or loading fails.
    /// </summary>
    public static KnowledgeBase Load(string dataRoot, HybridSearchOptions? hybrid = null)
    {
        var vectorsOf = hybrid is null
            ? null
            : hybrid.Measured ?? throw new ArgumentException(
                "Hybrid search from a data folder needs the measured model, to find its vectors.", nameof(hybrid));
        return Build(DataFiles.Read(dataRoot, vectorsOf), hybrid);
    }

    /// <summary>
    /// Builds each client's indexes from data read from anywhere, such as files or a database. With
    /// <paramref name="hybrid"/>, each client's vectors are checked against its own runbooks and tickets first.
    /// </summary>
    public static KnowledgeBase Build(IReadOnlyList<ClientData> clients, HybridSearchOptions? hybrid = null)
    {
        var partitions = new Dictionary<string, ClientPartition>(StringComparer.OrdinalIgnoreCase);
        foreach (var client in clients)
        {
            CheckClientId(client.Info.Id);
            partitions[client.Info.Id] = ClientPartition.Create(client, hybrid);
        }

        CheckTicketPrefixes(partitions.Values);
        return new KnowledgeBase(partitions);
    }

    /// <summary>
    /// The ticket ID prefixes of every client except <paramref name="clientId"/>, after the client guard. Only
    /// prefixes (such as "HL"), never IDs or content: the answer guard uses them to remove another client's ticket ID
    /// from answer prose.
    /// </summary>
    public IReadOnlySet<string> ForeignTicketPrefixes(string? clientId)
    {
        var own = GetClient(clientId);
        return _clients.Values.Where(c => c != own)
            .SelectMany(c => c.TicketPrefixes)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // A prefix names one client: if two clients shared one, the answer guard could not tell their tickets apart.
    private static void CheckTicketPrefixes(IEnumerable<ClientPartition> partitions)
    {
        var shared = partitions
            .SelectMany(p => p.TicketPrefixes.Select(prefix => (Prefix: prefix, Client: p.Info.Id)))
            .GroupBy(x => x.Prefix, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (shared is not null)
        {
            throw new FormatException(
                $"Clients {string.Join(" and ", shared.Select(x => $"'{x.Client}'").Order(StringComparer.Ordinal))} share the "
                + $"ticket ID prefix '{shared.Key}'. Each client needs its own prefix.");
        }
    }

    /// <summary>Client IDs become folder names and keys, so only lowercase letters, digits and hyphens are allowed.</summary>
    internal static void CheckClientId(string id)
    {
        if (!SafeId().IsMatch(id))
        {
            throw new FormatException($"Client ID '{id}' is invalid. Use lowercase letters, digits and hyphens.");
        }
    }

    /// <summary>The client guard. Throws unless the ID names exactly one known client.</summary>
    public ClientPartition GetClient(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ClientAccessException("A client ID is required. See the client list for valid IDs.");
        }

        if (!_clients.TryGetValue(clientId.Trim(), out var partition))
        {
            throw new ClientAccessException(
                $"Unknown client '{clientId}'. See the client list for valid IDs.");
        }

        return partition;
    }

    /// <summary>Ranked runbook sections of one client. The client guard runs before anything is embedded.</summary>
    public async Task<IReadOnlyList<RunbookHit>> SearchRunbooksAsync(
        string? clientId, string query, int maxResults = DefaultMaxResults, CancellationToken cancellationToken = default)
    {
        var client = GetClient(clientId);
        return (await client.RunbookIndex.SearchAsync(query, Clamp(maxResults), cancellationToken))
            .Select(r => new RunbookHit(
                r.Item.Runbook.Id,
                r.Item.Runbook.Title,
                r.Item.Section.Heading,
                Excerpt(r.Item.Section.Text),
                r.Item.Runbook.RelativePath,
                r.Score))
            .ToList();
    }

    public SectionResult GetRunbookSection(string? clientId, string runbookId, string? section = null)
    {
        var client = GetClient(clientId);

        if (string.IsNullOrWhiteSpace(runbookId) || !SafeId().IsMatch(runbookId.Trim().ToLowerInvariant()))
        {
            throw new ClientAccessException(
                $"'{runbookId}' is not a valid runbook ID. Use an ID returned by runbook search.");
        }

        if (!client.Runbooks.TryGetValue(runbookId.Trim(), out var runbook))
        {
            throw new ClientAccessException(
                $"Runbook '{runbookId}' was not found for client '{client.Info.Id}'.");
        }

        if (string.IsNullOrWhiteSpace(section))
        {
            var whole = string.Join(
                "\n\n",
                runbook.Sections.Select(s => $"## {s.Heading}\n\n{s.Text}"));
            return new SectionResult(runbook.Id, runbook.Title, null, whole, runbook.RelativePath);
        }

        var wanted = RunbookParser.Slugify(section);
        var match = runbook.Sections.FirstOrDefault(s => s.Slug == wanted)
            ?? runbook.Sections.FirstOrDefault(s => s.Slug.Contains(wanted, StringComparison.Ordinal));

        if (match is null)
        {
            var available = string.Join(", ", runbook.Sections.Select(s => $"\"{s.Heading}\""));
            throw new ClientAccessException(
                $"Section '{section}' not found in '{runbook.Id}'. Available sections: {available}.");
        }

        return new SectionResult(runbook.Id, runbook.Title, match.Heading, match.Text, runbook.RelativePath);
    }

    /// <summary>Past tickets of one client that match a problem. The client guard runs before anything is embedded.</summary>
    public async Task<IReadOnlyList<TicketHit>> FindSimilarTicketsAsync(
        string? clientId, string description, int maxResults = DefaultMaxResults, CancellationToken cancellationToken = default)
    {
        var client = GetClient(clientId);
        return (await client.TicketIndex.SearchAsync(description, Clamp(maxResults), cancellationToken))
            .Select(r => new TicketHit(
                r.Item.TicketId,
                r.Item.Title,
                r.Item.Opened,
                r.Item.Category,
                r.Item.Description,
                r.Item.Resolution,
                r.Score))
            .ToList();
    }

    /// <summary>
    /// Exact lookup of one ticket by its ID, inside one client. Ticket IDs aren't in the searched text,
    /// so "DC-1042" needs a lookup, not a search.
    /// </summary>
    public Ticket GetTicket(string? clientId, string ticketId)
    {
        var client = GetClient(clientId);

        if (string.IsNullOrWhiteSpace(ticketId))
        {
            throw new ClientAccessException("A ticket ID is required.");
        }

        var wanted = ticketId.Trim();
        return client.Tickets.FirstOrDefault(t => string.Equals(t.TicketId, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new ItemNotFoundException($"Ticket '{wanted}' was not found for client '{client.Info.Id}'.");
    }

    private static int Clamp(int maxResults) =>
        maxResults <= 0 ? DefaultMaxResults : Math.Min(maxResults, MaxResultsLimit);

    private static string Excerpt(string text, int maxLength = 240)
    {
        var flat = Regex.Replace(text, @"\s+", " ").Trim();
        return flat.Length <= maxLength ? flat : flat[..maxLength].TrimEnd() + "...";
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex SafeId();
}

/// <summary>One client's documents and search indexes. Nothing in here can see another client.</summary>
public sealed partial class ClientPartition
{
    private ClientPartition(
        ClientInfo info,
        Dictionary<string, Runbook> runbooks,
        List<Ticket> tickets,
        ISearchIndex<(Runbook Runbook, RunbookSection Section)> runbookIndex,
        ISearchIndex<Ticket> ticketIndex)
    {
        Info = info;
        Runbooks = runbooks;
        Tickets = tickets;
        RunbookIndex = runbookIndex;
        TicketIndex = ticketIndex;
    }

    public ClientInfo Info { get; }

    public Dictionary<string, Runbook> Runbooks { get; }

    public List<Ticket> Tickets { get; }

    public ISearchIndex<(Runbook Runbook, RunbookSection Section)> RunbookIndex { get; }

    public ISearchIndex<Ticket> TicketIndex { get; }

    /// <summary>
    /// The prefixes of this client's ticket IDs ("DC" for DC-1042), upper case. IDs that don't have the ticket-ID
    /// shape (2 to 4 letters, a hyphen, 3 to 6 digits) add none.
    /// </summary>
    public IReadOnlySet<string> TicketPrefixes { get; private init; } = new HashSet<string>();

    /// <summary>Everything of this client's that hybrid search needs a vector for.</summary>
    public IReadOnlyList<EmbeddingItem> EmbeddingItems => GetEmbeddingItems(Runbooks.Values, Tickets);

    public static ClientPartition Create(ClientData data, HybridSearchOptions? hybrid = null)
    {
        var info = data.Info;
        var runbooks = new Dictionary<string, Runbook>(StringComparer.OrdinalIgnoreCase);
        foreach (var runbook in data.Runbooks)
        {
            if (!runbooks.TryAdd(runbook.Id, runbook))
            {
                throw new FormatException($"Duplicate runbook ID '{runbook.Id}' for client '{info.Id}'.");
            }
        }

        var tickets = data.Tickets.ToList();

        ISearchIndex<(Runbook Runbook, RunbookSection Section)> runbookIndex;
        ISearchIndex<Ticket> ticketIndex;
        if (hybrid is null)
        {
            runbookIndex = new Bm25Index<(Runbook Runbook, RunbookSection Section)>();
            ticketIndex = new Bm25Index<Ticket>();
        }
        else
        {
            // Only this client's own vectors are used, and only after they match this client's own text exactly.
            var cache = data.Vectors
                ?? throw new EmbeddingCacheException($"There are no stored vectors for client '{info.Id}'.");
            cache.Validate(
                EmbeddingCacheHeader.ForDocuments(hybrid.Model, hybrid.ModelDigest),
                GetEmbeddingItems(runbooks.Values, tickets));

            runbookIndex = new HybridIndex<(Runbook Runbook, RunbookSection Section)>(
                hybrid,
                item => cache.VectorFor(EmbeddingItem.For(item.Runbook, item.Section)),
                item => EmbeddingItem.For(item.Runbook, item.Section).Id);
            ticketIndex = new HybridIndex<Ticket>(
                hybrid,
                ticket => cache.VectorFor(EmbeddingItem.For(ticket)),
                ticket => EmbeddingItem.For(ticket).Id);
        }

        foreach (var runbook in runbooks.Values)
        {
            // Citations name a section by its slug, so two sections of one runbook can't share one.
            var duplicate = runbook.Sections.GroupBy(s => s.Slug).FirstOrDefault(g => g.Count() > 1);
            if (duplicate is not null)
            {
                throw new FormatException(
                    $"Runbook '{runbook.RelativePath}' has two sections with the slug '{duplicate.Key}'. " +
                    "Rename one heading: citations need unique section IDs.");
            }

            // Title and tags are repeated so matches there count for more than matches in body text.
            var boost = $"{runbook.Title} {runbook.Title} {string.Join(' ', runbook.Tags)} {string.Join(' ', runbook.Tags)}";
            foreach (var section in runbook.Sections)
            {
                runbookIndex.Add((runbook, section), $"{boost} {section.Heading} {section.Heading} {section.Text}");
            }
        }

        foreach (var ticket in tickets)
        {
            ticketIndex.Add(
                ticket,
                $"{ticket.Title} {ticket.Title} {ticket.Category} {ticket.Description} {ticket.Resolution}");
        }

        return new ClientPartition(info, runbooks, tickets, runbookIndex, ticketIndex)
        {
            TicketPrefixes = tickets
                .Select(t => TicketIdShape().Match(t.TicketId.Trim()))
                .Where(m => m.Success)
                .Select(m => m.Groups[1].Value.ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal),
        };
    }

    [GeneratedRegex("^([A-Za-z]{2,4})-[0-9]{3,6}$")]
    private static partial Regex TicketIdShape();

    private static List<EmbeddingItem> GetEmbeddingItems(IEnumerable<Runbook> runbooks, IEnumerable<Ticket> tickets) =>
    [
        .. runbooks.SelectMany(runbook => runbook.Sections.Select(section => EmbeddingItem.For(runbook, section))),
        .. tickets.Select(EmbeddingItem.For)
    ];
}
