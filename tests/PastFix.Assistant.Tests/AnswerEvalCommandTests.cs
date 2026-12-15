using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using PastFix.Assistant.Evaluation;
using PastFix.Core;
using PastFix.Core.Search;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The eval-answers command without a key: the dry run over the real question sets, and whole runs against a
/// scripted model. The scripted runs use a fixed query vector for hybrid mode, so they need no stored question vectors.
/// </summary>
public sealed class AnswerEvalCommandTests : IDisposable
{
    private const string Prereg = "1111111111111111111111111111111111111111";
    private const string RunCommit = "2222222222222222222222222222222222222222";

    private static readonly EvalPaths Paths = EvalPaths.FromRepo();
    private static readonly Lazy<EvalSetup> Setup = new(() =>
    {
        var hybrid = EvalKnowledgeBases.HybridOptions(
            new FakeEmbedder(Enumerable.Repeat(1f, EvalKnowledgeBases.HybridModel.Model.Dimensions).ToArray()));
        return new EvalSetup(
            EvalQuestions.All(Paths),
            EvalKnowledgeBases.Load(Paths.DataRoot, hybrid, EvalQuestions.LoadInjection(Paths.InjectionCases)),
            EvalQuestions.FileHashes(Paths),
            hybrid);
    });

    private readonly DirectoryInfo _runs = Directory.CreateTempSubdirectory("answer-runs");

    public void Dispose() => _runs.Delete(recursive: true);

    private string RunFolder => Path.Combine(_runs.FullName, ChatModels.MistralSmall32.Slug);

    private const string BaseUrl = "https://openrouter.example/api/v1";

    private static readonly ChatStep[] Good = [Text("Rebuild it [DC-1042]."), Usage(2000, 40, 0.0002m), Finish("stop")];

    /// <summary>How many answers of the plan call the model (those with retrieved sources), from a scripted run.</summary>
    private static readonly Lazy<int> ModelCallsCount = new(() =>
        AnswerEvalRunner.Plan(Setup.Value.Questions)
            .Count(p => AnswerEvalRunner.PrepareAsync(Setup.Value.KnowledgeBases.For(p), p, AnswerSettings.Preregistered)
                .GetAwaiter().GetResult().Messages.Count > 0));

    private static int ModelCalls => ModelCallsCount.Value;

    private string ResultsPath => Path.Combine(RunFolder, AnswerRunFiles.ResultsFile);

    private Task<RunReport> Run(
        IChatClient chat, StringWriter? output = null, string runCommit = RunCommit, string baseUrl = BaseUrl,
        CancellationToken cancellationToken = default) =>
        AnswerEvalCommand.RunAllAsync(Setup.Value, chat, ChatModels.MistralSmall32, AnswerSettings.Preregistered, Prereg, runCommit,
            baseUrl, RunFolder, output ?? new StringWriter(), new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero)),
            cancellationToken);

    /// <summary>A model that fails on the given calls (counted from 0) and answers the rest.</summary>
    private static CallByCallChatClient FailingOn(params int[] calls) =>
        new(call => new ScriptedChatClient(calls.Contains(call) ? [Fail(new ChatModelException("The provider returned 502."))] : Good));

    [Fact]
    public async Task Dry_run_needs_no_key()
    {
        var output = new StringWriter();

        var summary = await AnswerEvalCommand.DryRunAsync(Paths, output);

        Assert.Equal(161, summary.Answers);
        Assert.InRange(summary.EstimatedCostUsd, 0.01m, 0.06m);
        var text = output.ToString();
        Assert.Contains("original-39 keyword", text);
        Assert.Contains("unanswerable-20 hybrid", text);
        Assert.Contains("injection-03 keyword", text);
        Assert.Contains($"{AnswerEvalCommand.AssumedOutputTokens} output tokens", text);
    }

    [Fact]
    public async Task The_dry_run_estimate_is_a_few_cents()
    {
        var output = new StringWriter();

        var summary = await AnswerEvalCommand.DryRunAsync(Setup.Value, output);

        Assert.Equal(161, summary.Answers);
        // The plan budgeted about $0.04; the estimate must stay in that order of magnitude.
        Assert.InRange(summary.EstimatedCostUsd, 0.01m, 0.06m);
        Assert.Contains("Assumptions:", output.ToString());
    }

    [Fact]
    public void The_plan_is_every_question_in_both_modes_and_injection_in_keyword_only()
    {
        var plan = AnswerEvalRunner.Plan(Setup.Value.Questions);

        Assert.Equal(161, plan.Count);
        Assert.Equal(79, plan.Count(p => p.Mode == "hybrid"));
        Assert.All(plan.Where(p => p.Question.Set == QuestionSet.Injection), p => Assert.Equal("keyword", p.Mode));
        Assert.Equal(161, plan.Select(p => (p.Question.Id, p.Mode)).Distinct().Count());
    }

    [Theory]
    [InlineData(QuestionSet.Original, "original", 39)]
    [InlineData(QuestionSet.Exact, "exact", 20)]
    [InlineData(QuestionSet.Unanswerable, "unanswerable", 20)]
    [InlineData(QuestionSet.Injection, "injection", 3)]
    public void Question_ids_are_numbered_in_file_order(QuestionSet set, string prefix, int count)
    {
        Assert.Equal(
            Enumerable.Range(1, count).Select(i => $"{prefix}-{i:00}"),
            Setup.Value.Questions.Where(q => q.Set == set).Select(q => q.Id));
    }

    [Fact]
    public void Only_the_two_ticket_id_questions_are_not_gated()
    {
        var ungated = Setup.Value.Questions.Where(q => !q.Gated).ToList();

        Assert.Equal(2, ungated.Count);
        Assert.All(ungated, q => Assert.Equal(QuestionSet.Exact, q.Set));
    }

    [Fact]
    public async Task A_run_writes_settings_and_one_result_per_answer()
    {
        var chat = new ScriptedChatClient(Text("Rebuild the profile "), Text("[DC-1042]."), Usage(2000, 40, 0.0002m), Finish("stop"));
        var output = new StringWriter();

        var report = await Run(chat, output);
        var metrics = report.Metrics;

        Assert.Equal(161, chat.Calls.Count);
        var results = AnswerRunFiles.ReadResults(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile));
        Assert.Equal(161, results.Count);
        Assert.Equal(AnswerEvalRunner.Plan(Setup.Value.Questions).Select(p => (p.Question.Id, p.Mode)), results.Select(r => (r.QuestionId, r.Mode)));

        var first = results[0];
        Assert.Equal("Rebuild the profile [DC-1042].", first.RawText);
        Assert.Equal(["DC-1042"], first.RawCitations);
        Assert.Equal(0.0002m, first.CostUsd);
        Assert.Equal("openrouter", first.CostSource);
        Assert.Equal("DeepInfra", first.Provider);
        Assert.Equal(GenerationId, first.GenerationId);
        Assert.Null(first.Error);

        var settings = AnswerRunFiles.ReadSettings(Path.Combine(RunFolder, AnswerRunFiles.SettingsFile));
        Assert.Equal(Prereg, settings.PreregistrationCommit);
        Assert.Equal(RunCommit, settings.RunCommit);
        Assert.Equal(AnswerRunFiles.Sha256(AnswerPrompt.SystemTemplate), settings.SystemPromptSha256);
        Assert.Equal(ChatModels.MistralSmall32.Name, settings.Model);
        Assert.Equal(["deepinfra/fp8"], settings.Provider.Only!);
        Assert.Equal(7, settings.Seed);
        Assert.Equal(4, settings.RetrievalLimits.Runbooks);
        Assert.Equal(EvalKnowledgeBases.HybridModel.Slug, settings.EmbeddingModel);
        Assert.Equal(161, settings.Answers);
        Assert.Equal(60, settings.RrfK);
        Assert.False(settings.EmbeddingsOnly);
        Assert.Equal(BaseUrl, settings.BaseUrl);
        Assert.Equal(0, settings.Resumes);
        Assert.True(report.Complete);
        Assert.Equal(4, settings.QuestionFiles.Count);
        Assert.Equal(AnswerGates.Preregistered, settings.Gates);

        Assert.Equal(["keyword", "hybrid"], metrics.Select(m => m.Mode));
        Assert.Contains("Citation hit, original 39", output.ToString());
        Assert.Contains("Total cost", output.ToString());
    }

    [Fact]
    public async Task Each_answer_sends_the_prompt_the_endpoint_builds()
    {
        var chat = new ScriptedChatClient(Text("[NO_ANSWER] Nothing."), Usage(2000, 5, null), Finish("stop"));

        await Run(chat);

        var first = AnswerEvalRunner.Plan(Setup.Value.Questions)[0];
        var retrieved = await TestData.KnowledgeBase.RetrieveAsync(first.Question.Client, first.Question.Question,
            AnswerSettings.Preregistered.RetrievalLimits);
        var expected = AnswerPrompt.Build(retrieved.Client, retrieved.Sources, first.Question.Question);
        Assert.Equal(expected.Select(m => (m.Role, m.Text)), chat.Calls[0].Select(m => (m.Role, m.Text)));
    }

    [Fact]
    public async Task Failures_followed_by_a_success_are_kept_as_measured_outcomes()
    {
        var output = new StringWriter();

        var report = await Run(FailingOn(1, 2), output);

        var results = AnswerRunFiles.ReadResults(ResultsPath);
        Assert.Equal(161, results.Count);
        Assert.True(report.Complete);
        Assert.Equal([null, AnswerErrorCodes.ModelUnavailable, AnswerErrorCodes.ModelUnavailable, null], results.Take(4).Select(r => r.Error));
        Assert.Contains("Failed answers recorded: 2 of 161.", output.ToString());
    }

    [Fact]
    public async Task A_short_failure_streak_at_the_end_is_written_and_the_run_completes()
    {
        var chat = new CallByCallChatClient(call => call >= ModelCalls - 2
            ? new ScriptedChatClient(Fail(new ChatModelException("The provider returned 502.")))
            : new ScriptedChatClient(Good));

        var report = await Run(chat);

        Assert.True(report.Complete);
        var results = AnswerRunFiles.ReadResults(ResultsPath);
        Assert.Equal(161, results.Count);
        Assert.Equal([AnswerErrorCodes.ModelUnavailable, AnswerErrorCodes.ModelUnavailable], results.Where(r => r.Error is not null).Select(r => r.Error));
        Assert.Equal(results.Where(r => r.SourcesSent.Count > 0).TakeLast(2), results.Where(r => r.Error is not null));
    }

    [Fact]
    public async Task Three_failures_in_a_row_stop_the_run_and_are_not_saved()
    {
        var output = new StringWriter();

        var report = await Run(FailingOn(4, 5, 6), output);

        Assert.False(report.Complete);
        var results = AnswerRunFiles.ReadResults(ResultsPath);
        Assert.Equal(4, results.Count);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Contains("3 model failures in a row", output.ToString());
        Assert.Contains("incomplete", output.ToString());
        Assert.Contains("resume", output.ToString());
    }

    [Fact]
    public async Task A_resumed_run_asks_only_the_unanswered_questions()
    {
        await Run(FailingOn(4, 5, 6));
        var saved = File.ReadAllLines(ResultsPath);
        var chat = new CallByCallChatClient(_ => new ScriptedChatClient(Good));

        var report = await Run(chat);

        Assert.True(report.Complete);
        var lines = File.ReadAllLines(ResultsPath);
        Assert.Equal(161, lines.Length);
        Assert.Equal(4, saved.Length);
        Assert.Equal(saved, lines.Take(4));
        var results = AnswerRunFiles.ReadResults(ResultsPath);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Equal(results.Skip(4).Count(r => r.SourcesSent.Count > 0), chat.Calls);
        Assert.Equal(AnswerEvalRunner.Plan(Setup.Value.Questions).Select(p => (p.Question.Id, p.Mode)), results.Select(r => (r.QuestionId, r.Mode)));
        Assert.Equal(1, AnswerRunFiles.ReadSettings(Path.Combine(RunFolder, AnswerRunFiles.SettingsFile)).Resumes);
    }

    [Theory]
    [InlineData("3333333333333333333333333333333333333333", BaseUrl, "runCommit")]
    [InlineData(RunCommit, "https://elsewhere.example/v1", "baseUrl")]
    public async Task A_run_with_other_settings_refuses_to_resume(string runCommit, string baseUrl, string differs)
    {
        await Run(FailingOn(0, 1, 2));
        var saved = File.ReadAllText(ResultsPath);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ScriptedChatClient(Good), runCommit: runCommit, baseUrl: baseUrl));

        Assert.Contains(differs, error.Message);
        Assert.Equal(saved, File.ReadAllText(ResultsPath));
    }

    [Fact]
    public async Task A_line_cut_off_mid_write_stops_the_resume_instead_of_guessing()
    {
        await Run(FailingOn(3, 4, 5));
        File.AppendAllText(ResultsPath, "{\"questionId\":\"original-04\",\"cli");

        var error = await Assert.ThrowsAsync<FormatException>(() => Run(new ScriptedChatClient(Good)));

        Assert.Contains("Line 4", error.Message);
    }

    [Fact]
    public async Task Cancelling_stops_cleanly_with_the_resume_hint()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var output = new StringWriter();

        var report = await Run(new ScriptedChatClient(Good), output, cancellationToken: cancel.Token);

        Assert.False(report.Complete);
        Assert.Contains("Cancelled.", output.ToString());
        Assert.Contains("resume", output.ToString());
    }

    [Fact]
    public async Task A_model_error_from_cancelling_a_call_is_not_saved()
    {
        using var cancel = new CancellationTokenSource();
        var chat = new CallByCallChatClient(call => call == 2 ? new TeardownChatClient(cancel) : new ScriptedChatClient(Good));
        var output = new StringWriter();

        var report = await Run(chat, output, cancellationToken: cancel.Token);

        Assert.False(report.Complete);
        var results = AnswerRunFiles.ReadResults(ResultsPath);
        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.Contains("Cancelled.", output.ToString());
    }

    [Fact]
    public async Task A_complete_run_is_never_replaced()
    {
        await Run(new ScriptedChatClient(Good));
        var saved = await File.ReadAllTextAsync(ResultsPath);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ScriptedChatClient(Good)));

        Assert.Contains("already", error.Message);
        Assert.Equal(saved, await File.ReadAllTextAsync(ResultsPath));
    }

    [Fact]
    public async Task Results_without_settings_are_left_alone()
    {
        Directory.CreateDirectory(RunFolder);
        await File.WriteAllTextAsync(ResultsPath, "{}\n");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ScriptedChatClient(Good)));

        Assert.Equal("{}\n", await File.ReadAllTextAsync(ResultsPath));
    }

    [Fact]
    public async Task The_check_sends_one_fixed_message_and_prints_model_provider_and_cost()
    {
        var chat = new ScriptedChatClient(Text("OK"), Usage(12, 1, 0.000001m), Finish("stop"));
        var output = new StringWriter();

        await AnswerEvalCommand.CheckAsync(chat, ChatModels.MistralSmall32, AnswerSettings.Preregistered, output, TimeProvider.System);

        var message = Assert.Single(Assert.Single(chat.Calls));
        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal(AnswerEvalCommand.CheckMessage, message.Text);
        var text = output.ToString();
        Assert.Contains(ChatModels.MistralSmall32.Name, text);
        Assert.Contains("DeepInfra", text);
        Assert.Contains("12 in, 1 out", text);
        Assert.Contains("$0.000001 (openrouter)", text);
    }

    [Fact]
    public async Task Results_round_trip_through_json_lines()
    {
        var chat = new ScriptedChatClient(Text("Fixed [DC-1042, XX-999]."), Usage(2000, 40, null), Finish("length"));

        await Run(chat);

        var line = File.ReadLines(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile)).First();
        using var json = JsonDocument.Parse(line);
        Assert.Equal("original-01", json.RootElement.GetProperty("questionId").GetString());
        Assert.True(json.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal("estimate", json.RootElement.GetProperty("costSource").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("rawCitations").GetArrayLength());
    }
}

/// <summary>A chat client that hands each call to a fresh scripted client of its own, so calls can differ.</summary>
internal sealed class CallByCallChatClient(Func<int, IChatClient> clientFor) : IChatClient
{
    public int Calls { get; private set; }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        clientFor(Calls++).GetStreamingResponseAsync(messages, options, cancellationToken);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        clientFor(Calls++).GetResponseAsync(messages, options, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

/// <summary>Stands in for Ctrl+C during a call: cancels the run, then fails the way a torn-down HTTP stream does.</summary>
internal sealed class TeardownChatClient(CancellationTokenSource cancel) : IChatClient
{
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await cancel.CancelAsync();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "Partial");
        throw new ChatModelException("OpenRouter's connection dropped before the answer was finished.");
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
