using System.Text.Json;
using PastFix.Core;

namespace PastFix.TestSupport;

/// <summary>
/// Keyword search for every golden question in every set: the top 20 IDs, in order, with their BM25 scores, and the
/// committed snapshot of them taken from the core library as copied from msp-runbook-mcp.
/// </summary>
public static class KeywordRankings
{
    public const int Depth = 20;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The snapshot lives next to the question sets in the repo.</summary>
    public static string SnapshotPath => Path.Combine(QuestionFiles.Folder, "keyword-rankings.json");

    public static List<QuestionRanking> ReadSnapshot() =>
        JsonSerializer.Deserialize<List<QuestionRanking>>(File.ReadAllText(SnapshotPath), Json)!;

    /// <summary>Every question of every set, searched with keywords on its own kind (runbooks or tickets).</summary>
    public static List<QuestionRanking> Rank(KnowledgeBase kb) =>
        QuestionFiles.All
            .SelectMany(Questions)
            .Select(q => new QuestionRanking(q.Client, q.Kind, q.Question, Search(kb, q, Depth)))
            .ToList();

    /// <summary>The top results of one question, as IDs with scores. Runbook sections are "runbook#section".</summary>
    public static List<RankedResult> Search(KnowledgeBase kb, QuestionRanking q, int depth) =>
        q.Kind == "ticket"
            ? kb.FindSimilarTickets(q.Client, q.Question, depth).Select(h => new RankedResult(h.TicketId, h.Score)).ToList()
            : kb.SearchRunbooks(q.Client, q.Question, depth).Select(h => new RankedResult($"{h.RunbookId}#{h.Section}", h.Score)).ToList();

    /// <summary>The questions of one set, with no results yet.</summary>
    public static IEnumerable<QuestionRanking> Questions(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray()
            .Select(q => new QuestionRanking(
                q.GetProperty("client").GetString()!,
                q.GetProperty("kind").GetString()!,
                q.GetProperty("question").GetString()!,
                []))
            .ToList();
    }

    /// <summary>True when both lists hold the same rankings, compared by content (records compare lists by reference).</summary>
    public static bool SameRankings(IReadOnlyList<QuestionRanking> a, IReadOnlyList<QuestionRanking> b) =>
        a.Count == b.Count && a.Zip(b).All(p =>
            (p.First.Client, p.First.Kind, p.First.Question) == (p.Second.Client, p.Second.Kind, p.Second.Question)
            && p.First.Results.SequenceEqual(p.Second.Results));

    public sealed record QuestionRanking(string Client, string Kind, string Question, List<RankedResult> Results);

    public sealed record RankedResult(string Id, double Score);
}
