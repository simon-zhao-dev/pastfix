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
    /// What the run measures, as repo-relative paths (a folder covers everything in it): all source code, the data,
    /// the golden question sets and their stored vectors, the evaluation's own question sets with their vectors, and the
    /// registered settings test, the test project file and the build files that decide how everything is compiled.
    /// </summary>
    public static IReadOnlyList<string> FrozenPaths { get; } =
    [
        "src",
        "data",
        "tests/PastFix.Core.Tests/golden-questions*.json",
        "tests/PastFix.Core.Tests/embeddings",
        "tests/PastFix.Assistant.Tests/questions",
        "tests/PastFix.Assistant.Tests/AnswerPreregistrationTests.cs",
        "tests/PastFix.Assistant.Tests/PastFix.Assistant.Tests.csproj",
        "Directory.Build.props",
        "PastFix.slnx"
    ];

    /// <summary>
    /// Checks the repository at <paramref name="repoRoot"/> against the freeze commit and returns the full hash of HEAD,
    /// the run commit. <paramref name="runFolder"/> (repo-relative) is the run's own output folder: its files may be
    /// present, so a stopped run can be resumed. Throws <see cref="InvalidOperationException"/> with what to do when
    /// any check fails.
    /// </summary>
    public static string Verify(string repoRoot, string preregistrationCommit, string? runFolder = null)
    {
        if (!FullHash().IsMatch(preregistrationCommit))
        {
            throw new InvalidOperationException(
                $"'{preregistrationCommit}' is not a full commit hash. Pass all 40 characters of the freeze commit (git rev-parse <commit>).");
        }

        string[] everythingButTheRun = runFolder is null ? ["."] : [".", $":(exclude){runFolder}"];
        var (status, _) = Git(repoRoot, ["status", "--porcelain", "--", .. everythingButTheRun]);
        if (status.Length > 0)
        {
            throw new InvalidOperationException(
                "The working tree has uncommitted or untracked changes, so the run would not match any commit. Commit or remove them first:\n"
                + status);
        }

        // Ignored files can change what the run reads too (a stray settings or data file); only build output is expected.
        var (ignored, _) = Git(repoRoot, ["status", "--porcelain", "--ignored", "--", .. FrozenPaths]);
        var unexpected = ignored.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !IsBuildOutput(line)).ToList();
        if (unexpected.Count > 0)
        {
            throw new InvalidOperationException(
                "There are ignored files inside the frozen paths, so the run might read something no commit has. Remove them first:\n"
                + string.Join('\n', unexpected));
        }

        var (_, ancestorExit) = Git(repoRoot, allowedExitCodes: [0, 1], "merge-base", "--is-ancestor", preregistrationCommit, "HEAD");
        if (ancestorExit != 0)
        {
            throw new InvalidOperationException(
                $"{preregistrationCommit} is not an ancestor of HEAD. Run from the branch that contains the freeze commit, without rebasing it.");
        }

        var (remote, _) = Git(repoRoot, "branch", "-r", "--contains", preregistrationCommit);
        if (remote.Length == 0)
        {
            throw new InvalidOperationException(
                $"{preregistrationCommit} is on no remote-tracking branch, so nothing shows it was committed before the run. "
                + "Push the branch (git push) and run again.");
        }

        var (changed, _) = Git(repoRoot, ["diff", "--name-only", preregistrationCommit, "HEAD", "--", .. FrozenPaths]);
        if (changed.Length > 0)
        {
            throw new InvalidOperationException(
                $"These frozen files changed after {preregistrationCommit}, so the run would not measure what was pre-registered:\n{changed}");
        }

        return Git(repoRoot, "rev-parse", "HEAD").Output;
    }

    // "!! src/PastFix.Core/bin/" and the like: the compiler's output folders, rebuilt from the committed source.
    private static bool IsBuildOutput(string line)
    {
        var path = line.Length > 3 ? line[3..].TrimEnd('/') : line;
        return line.StartsWith("!! ", StringComparison.Ordinal)
            && path.Split('/') is var parts
            && parts.Length >= 2
            && parts[^1] is "bin" or "obj";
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
