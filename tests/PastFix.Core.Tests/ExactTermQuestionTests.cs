namespace PastFix.Core.Tests;

/// <summary>
/// Checks the exact-term question file itself: labels and expected answers. Nothing is searched here; the search
/// results are in a separate test.
/// </summary>
public class ExactTermQuestionTests
{
    [Fact]
    public void Exact_term_questions_load_with_their_labels()
    {
        var questions = ExactTermQuestion.LoadAll();

        Assert.Equal(20, questions.Count);
        Assert.Equal(18, questions.Count(q => q.IsGated));
        Assert.All(questions, q => Assert.Contains(q.Kind, new[] { "ticket", "runbook" }));
        Assert.All(questions, q => Assert.False(string.IsNullOrWhiteSpace(q.Question)));
        Assert.Equal(questions.Count, questions.Select(q => q.Question).Distinct().Count());

        // The term sheet splits the questions evenly between the two styles.
        Assert.Equal(10, questions.Count(q => q.Style == TermStyle.Bare));
        Assert.Equal(10, questions.Count(q => q.Style == TermStyle.Sentence));
    }

    [Fact]
    public void Bare_questions_contain_nothing_but_the_term()
    {
        foreach (var q in ExactTermQuestion.LoadAll().Where(q => q.Style == TermStyle.Bare))
        {
            Assert.DoesNotContain(' ', q.Question);
        }
    }

    [Fact]
    public void Every_expected_answer_exists_for_its_client()
    {
        foreach (var q in ExactTermQuestion.LoadAll())
        {
            var client = TestData.KnowledgeBase.GetClient(q.Client);
            var exists = q.Kind == "runbook"
                ? client.Runbooks.ContainsKey(q.Expected)
                : client.Tickets.Any(t => t.TicketId == q.Expected);
            Assert.True(exists, $"{q.Expected} is not a {q.Kind} of {q.Client} (question: {q.Question})");
        }
    }
}
