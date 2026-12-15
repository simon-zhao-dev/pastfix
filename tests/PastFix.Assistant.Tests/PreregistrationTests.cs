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
    private const string RunFolder = "tests/PastFix.Assistant.Tests/answer-runs/model";

    private readonly DirectoryInfo _repo = Directory.CreateTempSubdirectory("prereg-repo");
    private readonly DirectoryInfo _remote = Directory.CreateTempSubdirectory("prereg-remote");

    public PreregistrationTests()
    {
        GitIn(_remote.FullName, "init", "-q", "--bare");
        Git("init", "-q", "-b", "main");
        Git("remote", "add", "origin", _remote.FullName);
        File.WriteAllText(Path.Combine(Root, ".gitignore"), "bin/\nobj/\n*.local\n");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "user.name", "Test");
        Git("config", "commit.gpgsign", "false");
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _repo, _remote })
        {
            // git makes some object files read-only.
            foreach (var file in folder.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                file.Attributes = FileAttributes.Normal;
            }

            folder.Delete(recursive: true);
        }
    }

    private string Root => _repo.FullName;

    private string Git(params string[] args) => GitIn(Root, args);

    private static string GitIn(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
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

    private void Write(string path, string content)
    {
        var full = Path.Combine(Root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private string Pushed(string path, string content)
    {
        var hash = Commit(path, content);
        Git("push", "-q", "origin", "main");
        return hash;
    }

    [Fact]
    public void A_clean_tree_after_the_freeze_commit_passes_and_gives_head()
    {
        var freeze = Pushed(Prompt, "prompt v1");
        var head = Commit("README.md", "results to come");

        Assert.Equal(head, Preregistration.Verify(Root, freeze));
    }

    [Fact]
    public void A_freeze_commit_that_was_never_pushed_is_refused()
    {
        var freeze = Commit(Prompt, "prompt v1");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));

        Assert.Contains("Push", error.Message);
    }

    [Fact]
    public void Build_output_in_frozen_folders_is_fine_but_other_ignored_files_are_refused()
    {
        var freeze = Pushed(Prompt, "prompt v1");
        Write("src/PastFix.Assistant/bin/Debug/PastFix.Assistant.dll", "binary");
        Write("src/PastFix.Assistant/obj/project.assets.json", "{}");
        Assert.Equal(freeze, Preregistration.Verify(Root, freeze));

        Write("src/PastFix.Assistant/extra.local", "a file no commit has");
        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));

        Assert.Contains("src/PastFix.Assistant/extra.local", error.Message);
    }

    [Fact]
    public void The_runs_own_files_may_be_present_so_a_stopped_run_can_resume()
    {
        var freeze = Pushed(Prompt, "prompt v1");
        Write($"{RunFolder}/results.jsonl", "{}\n");

        Assert.Equal(freeze, Preregistration.Verify(Root, freeze, RunFolder));
        Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));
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
        var freeze = Pushed(Prompt, "prompt v1");
        File.WriteAllText(Path.Combine(Root, "scratch.txt"), "untracked");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze, RunFolder));

        Assert.Contains("uncommitted", error.Message);
    }

    [Fact]
    public void A_commit_that_is_not_in_this_history_is_refused()
    {
        Pushed("README.md", "start");
        Git("checkout", "-q", "-b", "other");
        var elsewhere = Commit(Prompt, "prompt on another branch");
        Git("push", "-q", "origin", "other");
        Git("checkout", "-q", "main");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, elsewhere));

        Assert.Contains("not an ancestor", error.Message);
    }

    [Fact]
    public void A_frozen_file_changed_since_the_freeze_is_refused_and_named()
    {
        var freeze = Pushed(Prompt, "prompt v1");
        Commit("src/PastFix.Core/Search/Bm25Index.cs", "ranking v2");

        var error = Assert.Throws<InvalidOperationException>(() => Preregistration.Verify(Root, freeze));

        Assert.Contains("src/PastFix.Core/Search/Bm25Index.cs", error.Message);
    }

    [Fact]
    public void The_frozen_paths_cover_all_source_data_and_question_sets()
    {
        Assert.Equal(
            ["src", "data", "tests/PastFix.Core.Tests/golden-questions*.json", "tests/PastFix.Core.Tests/embeddings", "tests/PastFix.Assistant.Tests/questions",
                "tests/PastFix.Assistant.Tests/AnswerPreregistrationTests.cs", "tests/PastFix.Assistant.Tests/PastFix.Assistant.Tests.csproj",
                "Directory.Build.props", "PastFix.slnx"],
            Preregistration.FrozenPaths);

        // Every frozen path matches something, so a typo can't make the check pass vacuously.
        var repo = EvalPaths.FromRepo().RepoRoot;
        Assert.All(Preregistration.FrozenPaths, path => Assert.True(
            path.Contains('*')
                ? Directory.GetFiles(Path.Combine(repo, Path.GetDirectoryName(path)!), Path.GetFileName(path)).Length >= 2
                : File.Exists(Path.Combine(repo, path)) || Directory.Exists(Path.Combine(repo, path)),
            $"'{path}' matches nothing."));
    }
}
