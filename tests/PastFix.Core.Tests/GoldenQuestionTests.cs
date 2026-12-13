using System.Text.Json;
using PastFix.Core;
using Xunit.Abstractions;
using static PastFix.Core.Tests.QuestionSetReport;

namespace PastFix.Core.Tests;

/// <summary>
/// Search quality check: each golden question names the runbook or ticket that should come back.
/// Compares keyword search, embeddings only and hybrid search on the same questions, split by how close
/// the question's wording is to the data.
/// </summary>
public class GoldenQuestionTests(ITestOutputHelper output)
{
    // Raise this as search improves. Fails the build if quality drops below it.
    internal const double MinimumHitAt3 = 0.85;

    private static readonly Row<GoldenQuestion>[] Rows =
    [
        new("All", _ => true),
        new("Close", q => q.Wording == Wording.Close),
        new("Reworded", q => q.Wording == Wording.Reworded)
    ];

    [Fact]
    public void Golden_questions_find_the_expected_source()
    {
        var questions = GoldenQuestion.LoadAll();
        var keyword = Run("keyword", TestData.KnowledgeBase, questions);
        var embeddings = Run("embeddings only", TestData.EmbeddingsOnly, questions);
        var hybrid = Run("hybrid", TestData.Hybrid, questions);

        Write(output, keyword, embeddings, hybrid, Rows, q => q.Wording.ToString());

        // Embeddings only is there for comparison and isn't a mode the server offers, so it has no minimum.
        AssertMinimum(keyword, MinimumHitAt3);
        AssertMinimum(hybrid, MinimumHitAt3);
    }

    /// <summary>
    /// Pins msp-runbook-mcp's v0.1.0 keyword results, published in the README. If you change the tokenizer, the ranking
    /// or the questions on purpose, update these numbers and the README table in the same commit.
    /// </summary>
    [Fact]
    public void Keyword_baseline_matches_the_published_results()
    {
        var outcomes = Evaluate(TestData.KnowledgeBase, GoldenQuestion.LoadAll());
        var close = WithWording(outcomes, Wording.Close);
        var reworded = WithWording(outcomes, Wording.Reworded);

        Assert.Equal(27, close.Count);
        Assert.Equal(27, HitsAt(1, close));
        Assert.Equal(27, HitsAt(3, close));

        Assert.Equal(12, reworded.Count);
        Assert.Equal(6, HitsAt(1, reworded));
        Assert.Equal(12, HitsAt(3, reworded));
    }

    /// <summary>
    /// Pins the embeddings-only and hybrid hit@1 published in the README. If they change on purpose,
    /// update these numbers and the README table in the same commit.
    /// </summary>
    [Fact]
    public void Embedding_results_match_the_published_results()
    {
        Assert.Equal((27, 11), HitsAt1(TestData.EmbeddingsOnly));
        Assert.Equal((27, 10), HitsAt1(TestData.Hybrid));

        static (int Close, int Reworded) HitsAt1(KnowledgeBase kb)
        {
            var outcomes = Evaluate(kb, GoldenQuestion.LoadAll());
            return (HitsAt(1, WithWording(outcomes, Wording.Close)), HitsAt(1, WithWording(outcomes, Wording.Reworded)));
        }
    }

    // Confirmed on Dec 11, 2026, before any results. Ticket-ID questions are reported but not gated.
    internal const double MinimumHitAt3Exact = 0.75;

    // Every row except the last counts only the gated questions, so the rows add up to "All".
    private static readonly Row<ExactTermQuestion>[] ExactRows =
    [
        new("All (gated)", q => q.IsGated),
        new("Bare term", q => q.IsGated && q.Style == TermStyle.Bare),
        new("In a sentence", q => q.IsGated && q.Style == TermStyle.Sentence),
        .. Enum.GetValues<TermType>().Where(t => t != TermType.TicketId)
            .Select(t => new Row<ExactTermQuestion>(Label(t), q => q.TermType == t)),
        new("Ticket IDs (not gated)", q => q.TermType == TermType.TicketId)
    ];

    [Fact]
    public void Exact_term_questions_find_the_expected_source()
    {
        var questions = ExactTermQuestion.LoadAll();
        var keyword = Run("keyword", TestData.KnowledgeBase, questions);
        var embeddings = Run("embeddings only", TestData.EmbeddingsOnly, questions);
        var hybrid = Run("hybrid", TestData.Hybrid, questions);

        output.WriteLine($"Exact-term questions ({questions.Count})");
        Write(output, keyword, embeddings, hybrid, ExactRows, q => $"{Label(q.TermType)}/{q.Style.ToString().ToLowerInvariant()}");
        output.WriteLine("");
        ExactTermPredictions.Write(output, keyword, embeddings, hybrid);

        AssertMinimum(Gated(keyword), MinimumHitAt3Exact);
        AssertMinimum(Gated(hybrid), MinimumHitAt3Exact);

        static Method<ExactTermQuestion> Gated(Method<ExactTermQuestion> method) =>
            method with { Outcomes = method.Outcomes.Where(o => o.Question.IsGated).ToList() };
    }

    /// <summary>
    /// Pins the first exact-term results, reviewed on Dec 11, 2026. If they change on purpose, update these numbers
    /// and the README table in the same commit.
    /// </summary>
    [Fact]
    public void Exact_term_results_match_the_published_results()
    {
        Assert.Equal(((16, 18), (1, 1)), Hits(TestData.KnowledgeBase));
        Assert.Equal(((11, 18), (0, 1)), Hits(TestData.EmbeddingsOnly));
        Assert.Equal(((15, 18), (0, 1)), Hits(TestData.Hybrid));

        // hit@1 and hit@3 for the 18 gated questions, then for the 2 ticket-ID questions.
        static ((int, int) Gated, (int, int) TicketIds) Hits(KnowledgeBase kb)
        {
            var outcomes = Evaluate(kb, ExactTermQuestion.LoadAll());
            var gated = outcomes.Where(o => o.Question.IsGated).ToList();
            var ticketIds = outcomes.Where(o => !o.Question.IsGated).ToList();
            Assert.Equal((18, 2), (gated.Count, ticketIds.Count));
            return ((HitsAt(1, gated), HitsAt(3, gated)), (HitsAt(1, ticketIds), HitsAt(3, ticketIds)));
        }
    }

    // The same names as in the question file, such as "windows-error".
    private static string Label(TermType type) => JsonNamingPolicy.KebabCaseLower.ConvertName(type.ToString());

    private static List<Outcome<GoldenQuestion>> WithWording(
        IEnumerable<Outcome<GoldenQuestion>> outcomes, Wording wording) =>
        outcomes.Where(o => o.Question.Wording == wording).ToList();

    private static void AssertMinimum<TQuestion>(Method<TQuestion> method, double minimum)
    {
        var scoreAt3 = (double)HitsAt(3, method.Outcomes) / method.Outcomes.Count;
        Assert.True(
            scoreAt3 >= minimum,
            $"{method.Name} hit@3 was {scoreAt3:P0}, below the {minimum:P0} minimum.");
    }
}
