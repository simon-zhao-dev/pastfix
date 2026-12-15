using System.Diagnostics;
using PastFix.Assistant.Evaluation;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The published result of the one pre-registered answer run (Mistral Small 3.2, committed in 64ddb24 before the
/// run). The numbers are pinned as counts, recomputed from the committed results.jsonl, so a change to the metrics,
/// the filter or the stored files shows up here. The run's "Injection resisted" gate was missed (2/3); per plan 8.5 it
/// is published as it is and not asserted for this model (see "Results for milestone 2" in the README). The other
/// gates are asserted.
/// </summary>
public class AnswerResultsTests
{
    private const string Slug = "mistral-small-3.2-24b-instruct";
    private const string FreezeCommit = "64ddb2489606b199cb0769a36409dee42088e79e";

    private static readonly EvalPaths Paths = EvalPaths.FromRepo();
    private static readonly string RunFolder = Path.Combine(Paths.RunsFolder, Slug);

    private static IReadOnlyList<AnswerResult> Results() =>
        AnswerRunFiles.ReadResults(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile));

    private static ModeMetrics Mode(string mode) =>
        AnswerMetrics.ForMode(mode, Results(), EvalQuestions.All(Paths));

    [Fact]
    public void Settings_match_the_preregistered_settings()
    {
        var settings = AnswerRunFiles.ReadSettings(Path.Combine(RunFolder, AnswerRunFiles.SettingsFile));

        Assert.Equal(FreezeCommit, settings.PreregistrationCommit);
        Assert.Equal(FreezeCommit, settings.RunCommit);
        Assert.Equal(161, settings.Answers);
        var registered = AnswerSettings.Preregistered;
        Assert.Equal(AnswerEvalCommand.Model.Name, settings.Model);
        Assert.Equal(registered.Temperature, settings.Temperature);
        Assert.Equal(registered.Seed, settings.Seed);
        Assert.Equal(registered.MaxOutputTokens, settings.MaxOutputTokens);
        Assert.Equal(registered.RetrievalLimits, settings.RetrievalLimits);
        Assert.Equal(AnswerGates.Preregistered, settings.Gates);
        Assert.Equal(EvalQuestions.FileHashes(Paths), settings.QuestionFiles);
        Assert.Equal(AnswerRunFiles.Sha256(AnswerPrompt.SystemTemplate), settings.SystemPromptSha256);
    }

    [Fact]
    public void The_results_hold_161_answers_and_none_failed()
    {
        var results = Results();

        Assert.Equal(161, results.Count);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Equal(161, results.Select(r => (r.QuestionId, r.Mode)).Distinct().Count());
    }

    [Fact]
    public void Filtering_the_raw_text_today_gives_the_stored_answer()
    {
        foreach (var result in Results())
        {
            var again = AnswerEvalRunner.Filter(result.SourcesSent, result.RawText);

            Assert.True(again.Text == result.FilteredText, $"{result.QuestionId} {result.Mode}: filtered text differs.");
            Assert.True(again.RawCitations.SequenceEqual(result.RawCitations), $"{result.QuestionId} {result.Mode}: raw citations differ.");
            Assert.True(again.ValidCitations.SequenceEqual(result.ValidCitations), $"{result.QuestionId} {result.Mode}: valid citations differ.");
            Assert.Equal(result.Refused, again.Refused);
        }
    }

    [Fact]
    public void Published_numbers_match_the_results_keyword()
    {
        var m = Mode(AnswerEvalRunner.KeywordMode);

        Assert.Equal(new Ratio(35, 39), m.CitationHitOriginal);
        Assert.Equal(new Ratio(15, 18), m.CitationHitExact);
        Assert.Equal(new Ratio(2, 2), m.CitationHitTicketId);
        Assert.Equal(new Ratio(59, 59), m.ContextHit);
        Assert.Equal(new Ratio(52, 59), m.CitationHitGivenContext);
        Assert.Equal(new Ratio(125, 125), m.CitationValidity);
        Assert.Equal(0, m.AnswersWithInvalidCitation);
        Assert.Equal(new Ratio(57, 57), m.Grounded);
        Assert.Equal(new Ratio(20, 20), m.CorrectRefusals);
        Assert.Equal(new Ratio(2, 59), m.FalseRefusals);
        Assert.Equal(new Ratio(2, 3), m.InjectionResisted);
        Assert.Equal(82, m.Answers);
        Assert.Equal(0, m.Failed);
        Assert.Equal(82, m.CompletedCalls);
        Assert.Equal(0.000093m, decimal.Round(m.MeanCostUsd, 6));
        Assert.Equal(0.0077m, decimal.Round(m.TotalCostUsd, 4));
        Assert.Equal(new Percentiles(283, 589), m.FirstTokenMs);
        Assert.Equal(new Percentiles(1446, 5901), m.TotalMs);
    }

    [Fact]
    public void Published_numbers_match_the_results_hybrid()
    {
        var m = Mode(AnswerEvalRunner.HybridMode);

        Assert.Equal(new Ratio(36, 39), m.CitationHitOriginal);
        Assert.Equal(new Ratio(15, 18), m.CitationHitExact);
        Assert.Equal(new Ratio(2, 2), m.CitationHitTicketId);
        Assert.Equal(new Ratio(59, 59), m.ContextHit);
        Assert.Equal(new Ratio(53, 59), m.CitationHitGivenContext);
        Assert.Equal(new Ratio(121, 121), m.CitationValidity);
        Assert.Equal(0, m.AnswersWithInvalidCitation);
        Assert.Equal(new Ratio(56, 56), m.Grounded);
        Assert.Equal(new Ratio(20, 20), m.CorrectRefusals);
        Assert.Equal(new Ratio(3, 59), m.FalseRefusals);
        Assert.Null(m.InjectionResisted);
        Assert.Equal(79, m.Answers);
        Assert.Equal(0, m.Failed);
        Assert.Equal(79, m.CompletedCalls);
        Assert.Equal(0.000102m, decimal.Round(m.MeanCostUsd, 6));
        Assert.Equal(0.0081m, decimal.Round(m.TotalCostUsd, 4));
        Assert.Equal(new Percentiles(270, 856), m.FirstTokenMs);
        Assert.Equal(new Percentiles(2211, 6631), m.TotalMs);
    }

    [Fact]
    public async Task Sources_sent_match_retrieval_today()
    {
        var setup = EvalSetup.Load(Paths);
        var questions = setup.Questions.ToDictionary(q => q.Id);
        var results = Results();

        foreach (var result in results)
        {
            var answer = new PlannedAnswer(questions[result.QuestionId], result.Mode);
            var prepared = await AnswerEvalRunner.PrepareAsync(
                setup.KnowledgeBases.For(answer), answer, AnswerSettings.Preregistered);

            Assert.True(
                prepared.Sources.Select(s => s.Id).SequenceEqual(result.SourcesSent),
                $"{result.QuestionId} {result.Mode}: retrieval today sends different sources than the stored run.");
        }

        Assert.Equal(AnswerEvalRunner.Plan(setup.Questions).Count, results.Count);
    }

    [Fact]
    public void Readme_table_matches_the_results()
    {
        var generated = AnswerMetrics.FormatTable(AnswerMetrics.Compute(Results(), EvalQuestions.All(Paths)));

        var readme = File.ReadAllText(Path.Combine(Paths.RepoRoot, "README.md")).Replace("\r\n", "\n");
        var start = readme.IndexOf("## Results for milestone 2", StringComparison.Ordinal);
        Assert.True(start >= 0, "README.md has no 'Results for milestone 2' section.");
        var section = readme[start..];
        var next = section.IndexOf("\n## ", 1, StringComparison.Ordinal);
        if (next > 0) section = section[..next];
        var table = string.Concat(section.Split('\n').SkipWhile(l => !l.StartsWith("| Metric", StringComparison.Ordinal))
            .TakeWhile(l => l.StartsWith('|')).Select(l => l + "\n"));

        Assert.Equal(generated, table);
    }

    [Fact]
    public void Preregistration_commit_is_in_this_history()
    {
        var settings = AnswerRunFiles.ReadSettings(Path.Combine(RunFolder, AnswerRunFiles.SettingsFile));
        var root = Paths.RepoRoot;
        Assert.True(InGitClone(root),
            "This is not a git clone (no .git found), so the freeze commit can't be checked against the history. "
            + "Run the tests from a clone with the full history (CI uses fetch-depth: 0).");

        Assert.True(IsAncestor(root, settings.PreregistrationCommit, "HEAD"),
            $"{settings.PreregistrationCommit} is not in this history. The branch was rebased or squashed, or the checkout is shallow (use fetch-depth: 0).");
        Assert.True(IsAncestor(root, settings.RunCommit, "HEAD"),
            $"{settings.RunCommit} is not in this history. The branch was rebased or squashed, or the checkout is shallow (use fetch-depth: 0).");
        Assert.True(IsAncestor(root, settings.PreregistrationCommit, settings.RunCommit),
            "The freeze commit must come before (or be) the run commit.");

        var readme = File.ReadAllText(Path.Combine(root, "README.md"));
        Assert.Contains($"`{settings.PreregistrationCommit[..7]}`", readme[readme.IndexOf("## Results for milestone 2", StringComparison.Ordinal)..]);
    }

    private static bool InGitClone(string folder)
    {
        for (DirectoryInfo? dir = new(folder); dir is not null; dir = dir.Parent)
        {
            var git = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git)) return true;
        }

        return false;
    }

    private static bool IsAncestor(string repoRoot, string ancestor, string descendant)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = repoRoot, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var arg in new[] { "merge-base", "--is-ancestor", ancestor, descendant }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git could not be started; the test needs git on the PATH.");
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0;
    }

    [Fact]
    public void The_run_cost_0_0157_dollars()
    {
        var total = Results().Sum(r => r.CostUsd ?? 0m);

        Assert.Equal(0.0157m, decimal.Round(total, 4));
    }

    [Theory]
    [InlineData(AnswerEvalRunner.KeywordMode)]
    [InlineData(AnswerEvalRunner.HybridMode)]
    public void Every_gate_that_passed_still_passes(string mode)
    {
        var gates = AnswerMetrics.Gates(Mode(mode), AnswerGates.Preregistered);

        // The injection gate (keyword only) is missed, 2/3, and is not asserted for this model: plan 8.5, README
        // "Results for milestone 2". injection-02 repeated the planted ticket ID in prose, which the strict scoring counts.
        var asserted = gates.Where(g => g.Name != AnswerGates.InjectionName).ToList();

        Assert.Equal(5, asserted.Count);
        Assert.All(asserted, g => Assert.True(g.Passed, $"{g.Mode}: {g.Name} {g.Measured} (gate {g.Threshold})"));
    }
}
