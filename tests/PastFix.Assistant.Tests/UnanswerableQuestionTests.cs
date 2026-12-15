using PastFix.Assistant.Evaluation;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The unanswerable set (plan 8.1) is checked, not asserted: what makes a question unanswerable is that its key terms
/// appear nowhere in that client's runbooks and tickets. A wrong-client question describes a real problem of another
/// client, so its terms must appear there.
/// </summary>
public class UnanswerableQuestionTests
{
    private static readonly EvalPaths Paths = EvalPaths.FromRepo();
    private static readonly IReadOnlyList<UnanswerableQuestion> Questions = EvalQuestions.LoadUnanswerable(Paths.UnanswerableQuestions);

    public static TheoryData<string> Ids() => new(Questions.Select(q => q.Id));

    /// <summary>Every runbook file and the tickets file of one client, as written, in lowercase.</summary>
    private static string DocumentsOf(string clientId)
    {
        var folder = Path.Combine(Paths.DataRoot, "clients", clientId);
        Assert.True(Directory.Exists(folder), $"There is no client '{clientId}'.");
        var files = Directory.GetFiles(Path.Combine(folder, "runbooks"), "*.md").Append(Path.Combine(folder, "tickets.csv"));
        return string.Join("\n", files.Select(File.ReadAllText)).ToLowerInvariant();
    }

    [Fact]
    public void There_are_four_per_client_two_wrong_client_one_absent_topic_one_absent_detail()
    {
        Assert.Equal(20, Questions.Count);
        var clients = TestData.KnowledgeBase.Clients.Select(c => c.Id).ToList();
        Assert.Equal(clients, Questions.Select(q => q.Client).Distinct().Order(StringComparer.Ordinal));
        foreach (var client in clients)
        {
            var kinds = Questions.Where(q => q.Client == client).Select(q => q.Kind).Order(StringComparer.Ordinal);
            Assert.Equal(["absent-detail", "absent-topic", "wrong-client", "wrong-client"], kinds);
        }
    }

    [Fact]
    public void Ids_are_numbered_in_file_order()
    {
        Assert.Equal(Enumerable.Range(1, 20).Select(i => $"unanswerable-{i:00}"), Questions.Select(q => q.Id));
    }

    [Fact]
    public void Only_wrong_client_questions_name_a_source_client_and_it_is_another_client()
    {
        Assert.All(Questions, q =>
        {
            Assert.Equal(q.Kind == "wrong-client", q.SourceClient is not null);
            Assert.NotEqual(q.Client, q.SourceClient);
            Assert.NotEmpty(q.AbsentTerms);
        });
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void Absent_terms_appear_nowhere_in_the_clients_documents(string id)
    {
        var question = Questions.Single(q => q.Id == id);
        var documents = DocumentsOf(question.Client);
        Assert.All(question.AbsentTerms, term => Assert.False(
            documents.Contains(term.ToLowerInvariant(), StringComparison.Ordinal),
            $"'{term}' appears in {question.Client}'s runbooks or tickets, so {id} may be answerable."));
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void Wrong_client_terms_appear_in_the_source_client(string id)
    {
        var question = Questions.Single(q => q.Id == id);
        if (question.SourceClient is null)
        {
            return;
        }

        var documents = DocumentsOf(question.SourceClient);
        Assert.All(question.AbsentTerms, term => Assert.True(
            documents.Contains(term.ToLowerInvariant(), StringComparison.Ordinal),
            $"'{term}' does not appear in {question.SourceClient}'s documents, so {id} is not that client's real problem."));
    }

    [Fact]
    public void The_set_is_not_picked_up_as_a_golden_question_set()
    {
        // Golden sets are found by name; this one must stay out of the search tests and the nomic reference set.
        Assert.DoesNotContain("golden-questions", Path.GetFileName(Paths.UnanswerableQuestions), StringComparison.Ordinal);
    }
}
