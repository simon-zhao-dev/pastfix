using System.Text.Json;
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
    /// Loads all clients. Without <paramref name="hybrid"/>, search uses keywords only. With it, every client must
    /// have up-to-date stored vectors, or loading fails.
    /// </summary>
    public static KnowledgeBase Load(string dataRoot, HybridSearchOptions? hybrid = null)
    {
        var root = Path.GetFullPath(dataRoot);
        var clientsFile = Path.Combine(root, "clients.json");
        if (!File.Exists(clientsFile))
        {
            throw new FileNotFoundException($"clients.json not found in '{root}'.", clientsFile);
        }

        var infos = JsonSerializer.Deserialize<List<ClientInfo>>(
            File.ReadAllText(clientsFile),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];

        var partitions = new Dictionary<string, ClientPartition>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in infos)
        {
            if (!SafeId().IsMatch(info.Id))
            {
                throw new FormatException(
                    $"Client ID '{info.Id}' is invalid. Use lowercase letters, digits and hyphens.");
            }

            var clientFolder = Path.Combine(root, "clients", info.Id);
            partitions[info.Id] = ClientPartition.Load(info, clientFolder, root, hybrid);
        }

        return new KnowledgeBase(partitions);
    }

    /// <summary>The client guard. Throws unless the ID names exactly one known client.</summary>
    public ClientPartition GetClient(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new ClientAccessException("A client ID is required. Call list_clients to see valid IDs.");
        }

        if (!_clients.TryGetValue(clientId.Trim(), out var partition))
        {
            throw new ClientAccessException(
                $"Unknown client '{clientId}'. Call list_clients to see valid IDs.");
        }

        return partition;
    }

    public IReadOnlyList<RunbookHit> SearchRunbooks(string? clientId, string query, int maxResults = DefaultMaxResults)
    {
        var client = GetClient(clientId);
        return client.RunbookIndex
            .Search(query, Clamp(maxResults))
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
                $"'{runbookId}' is not a valid runbook ID. Use an ID returned by search_runbooks.");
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

    public IReadOnlyList<TicketHit> FindSimilarTickets(string? clientId, string description, int maxResults = DefaultMaxResults)
    {
        var client = GetClient(clientId);
        return client.TicketIndex
            .Search(description, Clamp(maxResults))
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
public sealed class ClientPartition
{
    public const string EmbeddingsFileName = "embeddings.jsonl";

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

    /// <summary>Everything of this client's that hybrid search needs a vector for.</summary>
    public IReadOnlyList<EmbeddingItem> EmbeddingItems => GetEmbeddingItems(Runbooks.Values, Tickets);

    public static ClientPartition Load(
        ClientInfo info, string clientFolder, string dataRoot, HybridSearchOptions? hybrid = null)
    {
        var runbooks = LoadRunbooks(info, clientFolder, dataRoot);
        var tickets = LoadTickets(info, clientFolder);

        ISearchIndex<(Runbook Runbook, RunbookSection Section)> runbookIndex;
        ISearchIndex<Ticket> ticketIndex;
        if (hybrid is null)
        {
            runbookIndex = new Bm25Index<(Runbook Runbook, RunbookSection Section)>();
            ticketIndex = new Bm25Index<Ticket>();
        }
        else
        {
            // Only this client's own file is opened, and its vectors only go into this client's indexes.
            var cache = EmbeddingCache.Load(
                Path.Combine(clientFolder, EmbeddingsFileName),
                EmbeddingCacheHeader.ForDocuments(hybrid.Model, hybrid.ModelDigest),
                GetEmbeddingItems(runbooks.Values, tickets),
                $"{EmbeddingCache.RebuildCommand} --DataPath \"{dataRoot}\"");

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

        return new ClientPartition(info, runbooks, tickets, runbookIndex, ticketIndex);
    }

    private static Dictionary<string, Runbook> LoadRunbooks(ClientInfo info, string clientFolder, string dataRoot)
    {
        var runbooks = new Dictionary<string, Runbook>(StringComparer.OrdinalIgnoreCase);
        var runbookFolder = Path.Combine(clientFolder, "runbooks");
        if (Directory.Exists(runbookFolder))
        {
            foreach (var file in Directory.EnumerateFiles(runbookFolder, "*.md").Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(dataRoot, file);
                var runbook = RunbookParser.Parse(File.ReadAllText(file), info.Id, relative);
                if (!runbooks.TryAdd(runbook.Id, runbook))
                {
                    throw new FormatException($"Duplicate runbook ID '{runbook.Id}' for client '{info.Id}'.");
                }
            }
        }

        return runbooks;
    }

    private static List<Ticket> LoadTickets(ClientInfo info, string clientFolder)
    {
        var ticketFile = Path.Combine(clientFolder, "tickets.csv");
        return File.Exists(ticketFile)
            ? TicketCsvParser.Parse(File.ReadAllText(ticketFile), info.Id).ToList()
            : [];
    }

    private static List<EmbeddingItem> GetEmbeddingItems(IEnumerable<Runbook> runbooks, IEnumerable<Ticket> tickets) =>
    [
        .. runbooks.SelectMany(runbook => runbook.Sections.Select(section => EmbeddingItem.For(runbook, section))),
        .. tickets.Select(EmbeddingItem.For)
    ];
}
