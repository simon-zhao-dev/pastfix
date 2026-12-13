using System.Text.Json;
using PastFix.Core.Search;

namespace PastFix.Core.Loading;

/// <summary>
/// Reads a data folder: data/clients.json, then each client's runbooks/*.md, tickets.csv and, for hybrid search,
/// one model's embeddings/&lt;slug&gt;.jsonl. Only reads; <see cref="KnowledgeBase.Build"/> checks the vectors and builds the indexes.
/// </summary>
public static class DataFiles
{
    /// <summary>
    /// Reads every client. With <paramref name="vectorsOf"/>, also reads that model's stored vectors from
    /// <see cref="EmbeddingPaths.ForClient"/>; without it, no vectors are read and none need to exist.
    /// </summary>
    public static IReadOnlyList<ClientData> Read(string dataRoot, MeasuredModel? vectorsOf)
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
            var vectors = vectorsOf is null
                ? null
                : EmbeddingCache.Read(EmbeddingPaths.ForClient(clientFolder, vectorsOf), RebuildCommand(vectorsOf, root));

            clients.Add(new ClientData(info, ReadRunbooks(info, clientFolder, root), ReadTickets(info, clientFolder), vectors));
        }

        return clients;
    }

    /// <summary>
    /// The command that rebuilds one model's vectors for this data folder. A model with no price runs locally
    /// (nomic, via Ollama) and can only be rebuilt where it was made.
    /// </summary>
    public static string RebuildCommand(MeasuredModel model, string? dataRoot = null) =>
        model.PricePerMillionTokens is null
            ? $"the embed command in the msp-runbook-mcp repo, where {model.Slug} vectors are made with Ollama"
            : $"{EmbeddingCache.RebuildCommand} --model {model.Slug}" + (dataRoot is null ? "" : $" --DataPath \"{dataRoot}\"");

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
