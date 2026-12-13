using System.Text.Json;
using PastFix.Core;

namespace PastFix.Core.Tests;

/// <summary>
/// Pins keyword search for every golden question in every set: the top 20 IDs, in order, with their BM25 scores.
/// The snapshot was taken from the core library as copied from msp-runbook-mcp, so this is the proof that moving
/// storage or adding the API changed nothing. Hit counts alone would miss a reordering below first place.
/// </summary>
public class KeywordRankingTests
{
    private const int Depth = 20;
    private const string SnapshotFile = "keyword-rankings.json";

    // Set to regenerate the snapshot. Only for a deliberate change to keyword search, committed with an explanation.
    private const string WriteVariable = "PASTFIX_WRITE_SNAPSHOT";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [Fact]
    public void Keyword_rankings_match_the_snapshot()
    {
        var actual = Rank(TestData.KnowledgeBase);
        var path = SnapshotPath();

        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
        {
            File.WriteAllText(path, JsonSerializer.Serialize(actual, Json) + "\n");
            return;
        }

        Assert.True(File.Exists(path), $"{path} is missing. Run the tests with {WriteVariable}=1 to create it.");
        var expected = JsonSerializer.Deserialize<List<QuestionRanking>>(File.ReadAllText(path), Json)!;

        Assert.Equal(59, expected.Count);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Question, actual[i].Question);
            Assert.True(
                expected[i].Results.SequenceEqual(actual[i].Results),
                $"Keyword ranking changed for [{expected[i].Client}] {expected[i].Question}");
        }
    }

    /// <summary>Every question of every set, searched with keywords on its own kind (runbooks or tickets).</summary>
    public static List<QuestionRanking> Rank(KnowledgeBase kb) =>
        QuestionFiles.All
            .SelectMany(Questions)
            .Select(q => new QuestionRanking(q.Client, q.Kind, q.Question, Search(kb, q)))
            .ToList();

    private static List<RankedResult> Search(KnowledgeBase kb, QuestionRanking q) =>
        q.Kind == "ticket"
            ? kb.FindSimilarTickets(q.Client, q.Question, Depth).Select(h => new RankedResult(h.TicketId, h.Score)).ToList()
            : kb.SearchRunbooks(q.Client, q.Question, Depth).Select(h => new RankedResult($"{h.RunbookId}#{h.Section}", h.Score)).ToList();

    private static IEnumerable<QuestionRanking> Questions(string path)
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

    // The snapshot lives next to this file in the repo, found the same way as the data folder.
    private static string SnapshotPath() =>
        Path.Combine(Path.GetDirectoryName(DataFolder.Resolve(null))!, "tests", "PastFix.Core.Tests", SnapshotFile);

    public sealed record QuestionRanking(string Client, string Kind, string Question, List<RankedResult> Results);

    public sealed record RankedResult(string Id, double Score);
}
