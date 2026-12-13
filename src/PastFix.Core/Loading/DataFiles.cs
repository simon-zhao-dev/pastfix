using System.Text.Json;

namespace PastFix.Core.Loading;

/// <summary>
/// Reads a data folder: data/clients.json, then each client's runbooks/*.md, tickets.csv and, for hybrid search,
/// embeddings.jsonl. Only reads; <see cref="KnowledgeBase.Build"/> checks the vectors and builds the indexes.
/// </summary>
public static class DataFiles
{
    public static IReadOnlyList<ClientData> Read(string dataRoot, bool withVectors)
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

        var clients = new List<ClientData>();
        foreach (var info in infos)
        {
            // Checked before the ID becomes part of a path.
            KnowledgeBase.CheckClientId(info.Id);

            var clientFolder = Path.Combine(root, "clients", info.Id);
            var vectors = withVectors
                ? EmbeddingCache.Read(
                    Path.Combine(clientFolder, ClientPartition.EmbeddingsFileName),
                    $"{EmbeddingCache.RebuildCommand} --DataPath \"{root}\"")
                : null;

            clients.Add(new ClientData(info, ReadRunbooks(info, clientFolder, root), ReadTickets(info, clientFolder), vectors));
        }

        return clients;
    }

    private static List<Runbook> ReadRunbooks(ClientInfo info, string clientFolder, string root)
    {
        var runbookFolder = Path.Combine(clientFolder, "runbooks");
        if (!Directory.Exists(runbookFolder))
        {
            return [];
        }

        return Directory.EnumerateFiles(runbookFolder, "*.md")
            .Order(StringComparer.Ordinal)
            .Select(file => RunbookParser.Parse(File.ReadAllText(file), info.Id, Path.GetRelativePath(root, file)))
            .ToList();
    }

    private static List<Ticket> ReadTickets(ClientInfo info, string clientFolder)
    {
        var ticketFile = Path.Combine(clientFolder, "tickets.csv");
        return File.Exists(ticketFile)
            ? TicketCsvParser.Parse(File.ReadAllText(ticketFile), info.Id).ToList()
            : [];
    }
}
