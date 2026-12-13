using System.Text.Json;
using PastFix.Core;
using static PastFix.TestSupport.KeywordRankings;

namespace PastFix.Core.Tests;

/// <summary>
/// Pins keyword search for every golden question in every set: the top 20 IDs, in order, with their BM25 scores.
/// The snapshot was taken from the core library as copied from msp-runbook-mcp, so this is the proof that moving
/// storage or adding the API changed nothing. Hit counts alone would miss a reordering below first place.
/// </summary>
public class KeywordRankingTests
{
    // Set to regenerate the snapshot. Only for a deliberate change to keyword search, committed with an explanation.
    private const string WriteVariable = "PASTFIX_WRITE_SNAPSHOT";

    [Fact]
    public void Keyword_rankings_match_the_snapshot()
    {
        var actual = Rank(TestData.KnowledgeBase);
        var path = SnapshotPath;

        if (Environment.GetEnvironmentVariable(WriteVariable) == "1")
        {
            File.WriteAllText(path, JsonSerializer.Serialize(actual, Json) + "\n");
            return;
        }

        Assert.True(File.Exists(path), $"{path} is missing. Run the tests with {WriteVariable}=1 to create it.");
        var expected = ReadSnapshot();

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
}
