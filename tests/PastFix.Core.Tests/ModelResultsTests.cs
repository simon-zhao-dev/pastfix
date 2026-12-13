using System.Text.Json;
using PastFix.Core;
using PastFix.Core.Search;
using Xunit.Abstractions;
using static PastFix.Core.Tests.QuestionSetReport;

namespace PastFix.Core.Tests;

/// <summary>
/// Search quality of each OpenRouter model on both golden-question sets, with the settings fixed before either run
/// (README, "Hybrid settings for milestone 1"). Keyword results don't depend on the model and are pinned in
/// <see cref="GoldenQuestionTests"/>. Measured once, on Dec 13, 2026; nothing was changed or re-run after.
/// </summary>
public class ModelResultsTests(ITestOutputHelper output)
{
    /// <summary>hit@1 and hit@3 on one group of questions.</summary>
    public readonly record struct Hits(int At1, int At3);

    /// <summary>
    /// What one model measured. Original: the 39 original questions, split into 27 close and 12 reworded. Exact: the
    /// 18 gated exact-term questions, then the 2 ticket-ID questions, which are reported but not gated.
    /// </summary>
    public sealed record Published(
        Hits EmbeddingsOnlyClose, Hits EmbeddingsOnlyReworded, Hits HybridClose, Hits HybridReworded,
        Hits EmbeddingsOnlyExact, Hits EmbeddingsOnlyTicketIds, Hits HybridExact, Hits HybridTicketIds,
        bool HybridGated)
    {
        public int HybridHitAt1Original39 => HybridClose.At1 + HybridReworded.At1;
    }

    /// <summary>
    /// The published results. If one changes, the ranking changed: say why in the commit, and update the README
    /// table with it. A model whose hybrid misses a gate gets HybridGated = false and its measured hit@3 here.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, Published> Results = new Dictionary<string, Published>
    {
        [EmbeddingModels.OpenAiTextEmbedding3Small.Slug] = new(
            EmbeddingsOnlyClose: new(27, 27), EmbeddingsOnlyReworded: new(11, 12),
            HybridClose: new(27, 27), HybridReworded: new(9, 12),
            EmbeddingsOnlyExact: new(14, 18), EmbeddingsOnlyTicketIds: new(0, 0),
            HybridExact: new(17, 18), HybridTicketIds: new(0, 1),
            HybridGated: true),
        [EmbeddingModels.Qwen3Embedding8B.Slug] = new(
            EmbeddingsOnlyClose: new(27, 27), EmbeddingsOnlyReworded: new(11, 12),
            HybridClose: new(27, 27), HybridReworded: new(10, 12),
            EmbeddingsOnlyExact: new(13, 18), EmbeddingsOnlyTicketIds: new(0, 1),
            HybridExact: new(15, 18), HybridTicketIds: new(0, 1),
            HybridGated: true)
    };

    public static TheoryData<string> Candidates() => new(EmbeddingModels.OpenRouterCandidates.Select(m => m.Slug));

    private static MeasuredModel BySlug(string slug) => EmbeddingModels.OpenRouterCandidates.Single(m => m.Slug == slug);

    [Fact]
    public void Every_candidate_has_published_results()
    {
        Assert.Equal(
            EmbeddingModels.OpenRouterCandidates.Select(m => m.Slug).Order(),
            Results.Keys.Order());
    }

    [Theory]
    [MemberData(nameof(Candidates))]
    public void Results_match_the_published_results(string slug)
    {
        var model = BySlug(slug);
        var embeddingsOnly = Measure(TestData.EmbeddingsOnlyWith(model));
        var hybrid = Measure(TestData.HybridWith(model));
        var keyword = Measure(TestData.KnowledgeBase);
        foreach (var (name, m) in new[] { ("keyword", keyword), ("embeddings only", embeddingsOnly), ("hybrid", hybrid) })
        {
            output.WriteLine(
                $"{slug} {name}: close {m.Close}, reworded {m.Reworded}, exact {m.Exact}, ticket IDs {m.TicketIds}");
        }

        var expected = Results[slug];
        Assert.Equal(
            (expected.EmbeddingsOnlyClose, expected.EmbeddingsOnlyReworded, expected.EmbeddingsOnlyExact, expected.EmbeddingsOnlyTicketIds),
            embeddingsOnly);
        Assert.Equal(
            (expected.HybridClose, expected.HybridReworded, expected.HybridExact, expected.HybridTicketIds),
            hybrid);
    }

    [Theory]
    [MemberData(nameof(Candidates))]
    public void Hybrid_meets_the_preregistered_gates(string slug)
    {
        var published = Results[slug];
        if (!published.HybridGated)
        {
            // Reported without a gate, by the decision recorded before the runs. The numbers are still pinned above.
            return;
        }

        var (close, reworded, exact, _) = Measure(TestData.HybridWith(BySlug(slug)));
        Assert.True((close.At3 + reworded.At3) / 39.0 >= GoldenQuestionTests.MinimumHitAt3, $"{slug} hybrid hit@3 on the original questions");
        Assert.True(exact.At3 / 18.0 >= GoldenQuestionTests.MinimumHitAt3Exact, $"{slug} hybrid hit@3 on the exact-term questions");
    }

    [Fact]
    public void The_default_model_is_the_one_the_rule_chose()
    {
        var chosen = DefaultModelRule.Choose(
            EmbeddingModels.OpenRouterCandidates.Select(m => (m, Results[m.Slug].HybridHitAt1Original39)).ToList());

        var settings = Path.Combine(DataFolder.Resolve(null), "..", "src", "PastFix.Api", "appsettings.json");
        using var json = JsonDocument.Parse(File.ReadAllText(settings));
        var configured = json.RootElement.GetProperty("OpenRouter").GetProperty("EmbeddingModel").GetString();

        Assert.Equal(EmbeddingModels.Qwen3Embedding8B, chosen);
        Assert.Equal(chosen.Slug, configured);
    }

    private static (Hits Close, Hits Reworded, Hits Exact, Hits TicketIds) Measure(KnowledgeBase kb)
    {
        var original = Evaluate(kb, GoldenQuestion.LoadAll());
        var exact = Evaluate(kb, ExactTermQuestion.LoadAll());
        return (
            Of(original.Where(o => o.Question.Wording == Wording.Close)),
            Of(original.Where(o => o.Question.Wording == Wording.Reworded)),
            Of(exact.Where(o => o.Question.IsGated)),
            Of(exact.Where(o => !o.Question.IsGated)));

        static Hits Of<T>(IEnumerable<Outcome<T>> outcomes)
        {
            var list = outcomes.ToList();
            return new Hits(HitsAt(1, list), HitsAt(3, list));
        }
    }
}
