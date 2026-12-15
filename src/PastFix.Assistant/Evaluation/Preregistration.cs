using System.Diagnostics;
using System.Text.RegularExpressions;

namespace PastFix.Assistant.Evaluation;

/// <summary>
/// The checks before the real run (plan task 14): the run is only worth publishing if what it measures was committed
/// before it, so it refuses to start on a dirty tree, from a history that doesn't contain the freeze commit, or after
/// any frozen file has changed since that commit.
/// </summary>
public static partial class Preregistration
{
    /// <summary>
    /// What the run measures, as repo-relative paths (a folder covers everything in it): the prompt, the answer settings,
    /// the chat model and its routing, the citation filter, the metrics and gates, retrieval and ranking, the data, and
    /// the question sets with their stored vectors.
    /// </summary>
    public static IReadOnlyList<string> FrozenPaths { get; } =
    [
        "src/PastFix.Assistant/AnswerPrompt.cs",
        "src/PastFix.Assistant/AnswerSettings.cs",
        "src/PastFix.Assistant/ChatModels.cs",
        "src/PastFix.Assistant/CitationFilter.cs",
        "src/PastFix.Assistant/Evaluation/AnswerMetrics.cs",
        "src/PastFix.Core/Answers",
        "src/PastFix.Core/Search",
        "data",
        EvalPaths.OriginalQuestionsFile,
        EvalPaths.ExactQuestionsFile,
        "tests/PastFix.Core.Tests/embeddings",
        "tests/PastFix.Assistant.Tests/questions"
    ];

    /// <summary>
    /// Checks the repository at <paramref name="repoRoot"/> against the freeze commit and returns the full hash of HEAD,
    /// the run commit. Throws <see cref="InvalidOperationException"/> with what to do when any check fails.
    /// </summary>
    public static string Verify(string repoRoot, string preregistrationCommit)
    {
        if (!FullHash().IsMatch(preregistrationCommit))
        {
            throw new InvalidOperationException(
                $"'{preregistrationCommit}' is not a full commit hash. Pass all 40 characters of the freeze commit (git rev-parse <commit>).");
        }

        var (status, _) = Git(repoRoot, "status", "--porcelain");
        if (status.Length > 0)
        {
            throw new InvalidOperationException(
                "The working tree has uncommitted or untracked changes, so the run would not match any commit. Commit or remove them first:\n"
                + status);
        }

        var (_, ancestorExit) = Git(repoRoot, allowedExitCodes: [0, 1], "merge-base", "--is-ancestor", preregistrationCommit, "HEAD");
        if (ancestorExit != 0)
        {
            throw new InvalidOperationException(
                $"{preregistrationCommit} is not an ancestor of HEAD. Run from the branch that contains the freeze commit, without rebasing it.");
        }

        var (changed, _) = Git(repoRoot, ["diff", "--name-only", preregistrationCommit, "HEAD", "--", .. FrozenPaths]);
        if (changed.Length > 0)
        {
            throw new InvalidOperationException(
                $"These frozen files changed after {preregistrationCommit}, so the run would not measure what was pre-registered:\n{changed}");
        }

        return Git(repoRoot, "rev-parse", "HEAD").Output;
    }

    private static (string Output, int ExitCode) Git(string repoRoot, params string[] args) => Git(repoRoot, [0], args);

    private static (string Output, int ExitCode) Git(string repoRoot, int[] allowedExitCodes, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("git could not be started. The run needs git on the PATH.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (!allowedExitCodes.Contains(process.ExitCode))
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error.Trim()}");
        }

        return (output.Result.Trim(), process.ExitCode);
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex FullHash();
}
