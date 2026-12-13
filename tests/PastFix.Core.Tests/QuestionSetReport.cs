using PastFix.Core;
using Xunit.Abstractions;

namespace PastFix.Core.Tests;

/// <summary>A search-quality question: what to search for, and the one runbook or ticket that should come back.</summary>
public interface ISearchQuestion
{
    string Client { get; }
    string Kind { get; }
    string Question { get; }
    string Expected { get; }
}

/// <summary>One question's results. Rank is 1 for the first result, or null if the expected ID didn't come back.</summary>
public sealed record Outcome<TQuestion>(
    TQuestion Question, IReadOnlyList<string> Ids, IReadOnlyList<double> Scores, int? Rank)
{
    /// <summary>The first two results have the same score, so the tie-break rule decided which came first.</summary>
    public bool TiedForFirst => Scores.Count > 1 && Scores[0] == Scores[1];
}

/// <summary>One search method's results for a whole question set.</summary>
public sealed record Method<TQuestion>(string Name, List<Outcome<TQuestion>> Outcomes);

/// <summary>A row in the score table: a name and which questions it counts.</summary>
public sealed record Row<TQuestion>(string Name, Func<TQuestion, bool> Includes);

/// <summary>Runs a question set against a knowledge base and prints the comparison used in the README and articles.</summary>
public static class QuestionSetReport
{
    public static Method<TQuestion> Run<TQuestion>(string name, KnowledgeBase kb, IEnumerable<TQuestion> questions)
        where TQuestion : ISearchQuestion =>
        new(name, Evaluate(kb, questions));

    public static List<Outcome<TQuestion>> Evaluate<TQuestion>(KnowledgeBase kb, IEnumerable<TQuestion> questions)
        where TQuestion : ISearchQuestion =>
        questions.Select(question =>
        {
            // Ask for the maximum, not the default 5, so a question that drops out of the top 5 still gets a rank.
            var hits = question.Kind == "ticket"
                ? kb.FindSimilarTickets(question.Client, question.Question, KnowledgeBase.MaxResultsLimit)
                    .Select(h => (Id: h.TicketId, h.Score)).ToList()
                : kb.SearchRunbooks(question.Client, question.Question, KnowledgeBase.MaxResultsLimit)
                    .Select(h => (Id: h.RunbookId, h.Score)).ToList();

            var index = hits.FindIndex(h => h.Id == question.Expected);
            return new Outcome<TQuestion>(
                question,
                hits.Select(h => h.Id).ToList(),
                hits.Select(h => h.Score).ToList(),
                index < 0 ? null : index + 1);
        }).ToList();

    public static int HitsAt<TQuestion>(int k, IEnumerable<Outcome<TQuestion>> outcomes) =>
        outcomes.Count(o => o.Rank <= k);

    /// <summary>
    /// Prints each method's answers, the score table, the rank changes from keyword to hybrid and the number of
    /// results returned. <paramref name="label"/> is the column that says what kind of question changed rank.
    /// </summary>
    public static void Write<TQuestion>(
        ITestOutputHelper output,
        Method<TQuestion> keyword,
        Method<TQuestion> embeddings,
        Method<TQuestion> hybrid,
        IReadOnlyList<Row<TQuestion>> rows,
        Func<TQuestion, string> label)
        where TQuestion : ISearchQuestion
    {
        Method<TQuestion>[] methods = [keyword, embeddings, hybrid];
        foreach (var method in methods)
        {
            WriteQuestions(output, method);
        }

        WriteScores(output, methods, rows);
        WriteRankChanges(output, keyword, embeddings, hybrid, label);
        WriteResultCounts(output, methods);
    }

    private static void WriteQuestions<TQuestion>(ITestOutputHelper output, Method<TQuestion> method)
        where TQuestion : ISearchQuestion
    {
        output.WriteLine($"--- {method.Name} ---");
        foreach (var outcome in method.Outcomes)
        {
            var label = outcome.Rank <= 3 ? "PASS" : outcome.Rank <= 5 ? "TOP5" : "MISS";
            output.WriteLine(
                $"{label}  [{outcome.Question.Client}] {outcome.Question.Question}  ->  {string.Join(", ", outcome.Ids.Take(5))}");
        }

        output.WriteLine("");
    }

    private static void WriteScores<TQuestion>(
        ITestOutputHelper output, Method<TQuestion>[] methods, IReadOnlyList<Row<TQuestion>> rows)
    {
        var width = Math.Max(10, rows.Max(r => r.Name.Length));
        output.WriteLine(new string(' ', width + 4) + string.Concat(methods.Select(m => $"   {m.Name,-20}")));
        output.WriteLine("Questions".PadRight(width) + $" {"n",3}" + string.Concat(methods.Select(_ => $"   {"hit@1",6} {"hit@3",6} {"hit@5",6}")));
        foreach (var row in rows)
        {
            var selected = methods.Select(m => m.Outcomes.Where(o => row.Includes(o.Question)).ToList()).ToList();
            var cells = selected.Select(o => $"   {Cell(1, o)} {Cell(3, o)} {Cell(5, o)}");
            output.WriteLine(row.Name.PadRight(width) + $" {selected[0].Count,3}" + string.Concat(cells));
        }

        output.WriteLine("");

        static string Cell(int k, List<Outcome<TQuestion>> outcomes) => $"{$"{HitsAt(k, outcomes)}/{outcomes.Count}",6}";
    }

    private static void WriteRankChanges<TQuestion>(
        ITestOutputHelper output,
        Method<TQuestion> before,
        Method<TQuestion> embeddings,
        Method<TQuestion> after,
        Func<TQuestion, string> kind)
        where TQuestion : ISearchQuestion
    {
        output.WriteLine($"Rank changes, {before.Name} -> {after.Name} ({embeddings.Name} rank in brackets)");
        var unchanged = 0;
        for (var i = 0; i < before.Outcomes.Count; i++)
        {
            var (oldRank, newRank) = (before.Outcomes[i].Rank, after.Outcomes[i].Rank);
            if (oldRank == newRank)
            {
                unchanged++;
                continue;
            }

            var label = (newRank ?? int.MaxValue) < (oldRank ?? int.MaxValue) ? "IMPROVED" : "WORSE";
            var question = after.Outcomes[i].Question;
            output.WriteLine(
                $"{label,-8}  {Show(oldRank),2} -> {Show(newRank),-2} [{Show(embeddings.Outcomes[i].Rank)}]  " +
                $"{kind(question),-8}  {question.Expected}  {question.Question}");
        }

        output.WriteLine($"Unchanged: {unchanged}. First place decided by the tie-break: {after.Outcomes.Count(o => o.TiedForFirst)}.");
        output.WriteLine("");

        static string Show(int? rank) => rank?.ToString() ?? "-";
    }

    // Weak matches are a cost: the assistant reads every result it gets.
    private static void WriteResultCounts<TQuestion>(ITestOutputHelper output, Method<TQuestion>[] methods)
    {
        output.WriteLine($"Results returned, at the default of {KnowledgeBase.DefaultMaxResults}");
        foreach (var method in methods)
        {
            var counts = method.Outcomes.Select(o => Math.Min(o.Ids.Count, KnowledgeBase.DefaultMaxResults)).ToList();
            output.WriteLine(
                $"{method.Name,-16} average {counts.Average():F2}, " +
                $"questions with fewer than {KnowledgeBase.DefaultMaxResults}: {counts.Count(c => c < KnowledgeBase.DefaultMaxResults)}");
        }
    }
}
