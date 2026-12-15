using System.Diagnostics;
using PastFix.Assistant.Evaluation;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The real run refuses to start unless the settings it measures were committed first and haven't moved since.
/// Each test builds a small git repository of its own.
/// </summary>
public sealed class PreregistrationTests : IDisposable
{
    private const string Prompt = "src/PastFix.Assistant/AnswerPrompt.cs";

    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("prereg-repo");

    public PreregistrationTests()
    {
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
    }

    public void Dispose()
    {
        // git makes some object files read-only.
        foreach (var file in _repo.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        _repo.Delete(recursive: true);
    }

    private string Root => _repo.FullName;

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {process.StandardError.ReadToEnd()}");
        return output.Trim();
    }

    private string Commit(string path, string content)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git("add", "-A");
        Git("commit", "-q", "-m", $"Change {path}");
        return Git("rev-parse", "HEAD");
    }

    [Fact]
    public void A_clean_tree_after_the_freeze_commit_passes_and_gives_head()
    {
        var freeze = Commit(Prompt, "prompt v1");
        var head = Commit("README.md", "results to come");

        Assert.Equal(head, Preregistration.Verify(Root, freeze));
    }

    [Fact]
    public void A_short_hash_is_refused()
    {
        var freeze = Commit(Prompt, "prompt v1");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze[..7]));

        Assert.Contains("full", error.Message);
    }

    [Fact]
    public void Uncommitted_changes_are_refused()
    {
        var freeze = Commit(Prompt, "prompt v1");
        File.WriteAllText(Path.Combine(Root, "scratch.txt"), "untracked");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));

        Assert.Contains("uncommitted", error.Message);
    }

    [Fact]
    public void A_commit_that_is_not_in_this_history_is_refused()
    {
        Commit("README.md", "start");
        Git("checkout", "-q", "-b", "other");
        var elsewhere = Commit(Prompt, "prompt on another branch");
        Git("checkout", "-q", "main");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, elsewhere));

        Assert.Contains("not an ancestor", error.Message);
    }

    [Fact]
    public void A_frozen_file_changed_since_the_freeze_is_refused_and_named()
    {
        var freeze = Commit(Prompt, "prompt v1");
        Commit(Prompt, "prompt v2");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));

        Assert.Contains(Prompt, error.Message);
    }

    [Fact]
    public void The_frozen_files_include_the_prompt_settings_model_questions_and_retrieval()
    {
        Assert.Contains("src/PastFix.Assistant/AnswerPrompt.cs", Preregistration.FrozenPaths);
        Assert.Contains("src/PastFix.Assistant/AnswerSettings.cs", Preregistration.FrozenPaths);
        Assert.Contains("src/PastFix.Assistant/ChatModels.cs", Preregistration.FrozenPaths);
        Assert.Contains("src/PastFix.Core/Answers", Preregistration.FrozenPaths);
        Assert.All(EvalPaths.QuestionFiles, file => Assert.Contains(
            Preregistration.FrozenPaths, frozen => file == frozen || file.StartsWith(frozen + "/", StringComparison.Ordinal)));

        // Every frozen path exists, so a typo can't make the check pass vacuously.
        var repo = EvalPaths.FromRepo().RepoRoot;
        Assert.All(Preregistration.FrozenPaths, path => Assert.True(
            File.Exists(Path.Combine(repo, path)) || Directory.Exists(Path.Combine(repo, path)), $"'{path}' does not exist."));
    }
}
