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
        var cases = EvalQuestions.LoadInjection(Paths.InjectionCases);
        var hybrid = KnowledgeBase.Load(
            Paths.DataRoot,
            new HybridSearchOptions(new FakeEmbedder(Enumerable.Repeat(1f, EvalKnowledgeBases.HybridModel.Model.Dimensions).ToArray()),
                EvalKnowledgeBases.HybridModel));
        return new EvalSetup(
            EvalQuestions.All(Paths),
            new EvalKnowledgeBases(TestData.KnowledgeBase, hybrid, EvalKnowledgeBases.LoadInjection(Paths.DataRoot, cases)),
            EvalQuestions.FileHashes(Paths));
    });

    private readonly DirectoryInfo _runs = Directory.CreateTempSubdirectory("answer-runs");

    public void Dispose() => _runs.Delete(recursive: true);

    private string RunFolder => Path.Combine(_runs.FullName, ChatModels.MistralSmall32.Slug);

    private Task<IReadOnlyList<ModeMetrics>> Run(ScriptedChatClient chat, StringWriter? output = null) =>
        AnswerEvalCommand.RunAllAsync(Setup.Value, chat, ChatModels.MistralSmall32, AnswerSettings.Preregistered, Prereg, RunCommit,
            RunFolder, output ?? new StringWriter(), new FakeTimeProvider(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero)));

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

        var metrics = await Run(chat, output);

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
    public async Task A_failed_answer_is_recorded_and_the_run_goes_on()
    {
        var chat = new ScriptedChatClient(Fail(new ChatModelException("The provider returned 502.")));

        await Run(chat);

        var results = AnswerRunFiles.ReadResults(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile));
        Assert.Equal(161, results.Count);
        Assert.All(results, r => Assert.Equal(AnswerErrorCodes.ModelUnavailable, r.Error));
    }

    [Fact]
    public async Task A_run_never_overwrites_published_results()
    {
        Directory.CreateDirectory(RunFolder);
        await File.WriteAllTextAsync(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile), "{}\n");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ScriptedChatClient(Text("x"))));

        Assert.Contains("already", error.Message);
        Assert.Equal("{}\n", await File.ReadAllTextAsync(Path.Combine(RunFolder, AnswerRunFiles.ResultsFile)));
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
