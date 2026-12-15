using System.Text.Json;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>A throwaway data folder with made-up clients, for cases the demo data can't show.</summary>
public sealed class TempDataFolder : IDisposable
{
    public static readonly EmbeddingModel Model = new("test-model", 2, "document: ", "query: ");
    public const string ModelDigest = "digest-1";

    /// <summary>The same model with a slug, which names its vector files, and a price, so it counts as embeddable here.</summary>
    public static readonly MeasuredModel Measured = new(Model, "test-model", ModelDigest, 0.01m);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("runbook-mcp-tests");
    private readonly List<string> _clientIds = [];

    public string Root => _root.FullName;

    /// <summary>
    /// A full copy of a data folder, for tests that need the demo data plus a planted document. The repo's data/ is
    /// never changed: the golden rankings depend on it. Don't call <see cref="AddClient"/> on a copy.
    /// </summary>
    public static TempDataFolder CopyOf(string dataRoot)
    {
        var copy = new TempDataFolder();
        var source = Path.GetFullPath(dataRoot);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(copy.Root, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return copy;
    }

    public string CachePath(string clientId) =>
        EmbeddingPaths.ForClient(Path.Combine(Root, "clients", clientId), Measured);

    /// <summary>Adds a client with one runbook, "{id}-runbook", and the given tickets.</summary>
    public TempDataFolder AddClient(string id, string runbookText, params (string Id, string Title)[] tickets)
    {
        _clientIds.Add(id);
        File.WriteAllText(
            Path.Combine(Root, "clients.json"),
            JsonSerializer.Serialize(_clientIds.Select(c => new ClientInfo(c, c, null))));

        var runbooks = Directory.CreateDirectory(Path.Combine(Root, "clients", id, "runbooks")).FullName;
        File.WriteAllText(Path.Combine(runbooks, $"{id}-runbook.md"), $"# Runbook\n\n## Steps\n{runbookText}\n");

        var rows = tickets.Select(t => $"{t.Id},2026-01-01,{t.Title},,,test\n");
        File.WriteAllText(
            Path.Combine(Root, "clients", id, "tickets.csv"),
            "ticket_id,opened,title,description,resolution,category\n" + string.Concat(rows));
        return this;
    }

    /// <summary>Writes a cache for one client, giving all of its documents the same vector.</summary>
    public TempDataFolder Embed(string clientId, params float[] vector)
    {
        var items = KnowledgeBase.Load(Root).GetClient(clientId).EmbeddingItems;
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath(clientId))!);
        EmbeddingCache.Write(
            CachePath(clientId),
            EmbeddingCacheHeader.ForDocuments(Model, ModelDigest),
            items.Select(item => (item, vector)));
        return this;
    }

    public KnowledgeBase LoadHybrid(IQueryEmbedder embedder, string? liveDigest = ModelDigest) =>
        KnowledgeBase.Load(Root, new HybridSearchOptions(embedder, Measured) { ModelDigest = liveDigest });

    public void Dispose() => _root.Delete(recursive: true);
}
