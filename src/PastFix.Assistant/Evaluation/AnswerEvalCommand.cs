using System.Globalization;
using Microsoft.Extensions.AI;
using PastFix.Core.Search;

namespace PastFix.Assistant.Evaluation;

/// <summary>
/// Everything a run reads: the questions, the knowledge bases to search, the question files' hashes, and the hybrid
/// settings the hybrid knowledge base was built with (recorded in settings.json).
/// </summary>
public sealed record EvalSetup(
    IReadOnlyList<EvalQuestion> Questions,
    EvalKnowledgeBases KnowledgeBases,
    IReadOnlyDictionary<string, string> QuestionFileHashes,
    HybridSearchOptions Hybrid)
{
    /// <summary>The real setup from the repo. Hybrid mode needs the stored question vectors of <see cref="EvalKnowledgeBases.HybridModel"/>.</summary>
    public static EvalSetup Load(EvalPaths paths)
    {
        var hybrid = EvalKnowledgeBases.HybridOptions(EvalKnowledgeBases.StoredQuestions(paths));
        return new EvalSetup(
            EvalQuestions.All(paths),
            EvalKnowledgeBases.Load(paths.DataRoot, hybrid, EvalQuestions.LoadInjection(paths.InjectionCases)),
            EvalQuestions.FileHashes(paths),
            hybrid);
    }
}

/// <summary>
/// How a run ended: the metrics over the answers saved so far, and whether all planned answers are in. An incomplete
/// run's metrics are not results.
/// </summary>
public sealed record RunReport(IReadOnlyList<ModeMetrics> Metrics, bool Complete, int Answers, int Planned);

/// <summary>What a dry run would send: the number of answers, the estimated input tokens and the estimated cost.</summary>
public sealed record DryRunSummary(int Answers, long EstimatedInputTokens, decimal EstimatedCostUsd);

/// <summary>
/// The <c>eval-answers</c> command (plan 8): a dry run that sends nothing, a one-message connectivity check, and the
/// pre-registered run that writes settings.json and results.jsonl and prints the metrics.
/// </summary>
public static class AnswerEvalCommand
{
    /// <summary>The model under evaluation in milestone 2.</summary>
    public static ChatModel Model => ChatModels.MistralSmall32;

    /// <summary>The one message of the connectivity check. Its answer is not part of any result.</summary>
    public const string CheckMessage = "Reply with OK.";

    /// <summary>The dry run's assumption for the answer length (the prompt asks for at most 200 words).</summary>
    public const int AssumedOutputTokens = 250;

    /// <summary>The dry run's rough token count: about four characters per token for English text.</summary>
    public const int CharactersPerToken = 4;

    /// <summary>
    /// Lists every planned answer with the sources it would send and the size of its prompt, then the estimated cost
    /// at the pinned prices. Sends nothing and needs no key.
    /// </summary>
    public static Task<DryRunSummary> DryRunAsync(EvalPaths paths, TextWriter output, CancellationToken cancellationToken = default) =>
        DryRunAsync(EvalSetup.Load(paths), output, cancellationToken);

    /// <summary>The dry run over a given setup.</summary>
    public static async Task<DryRunSummary> DryRunAsync(EvalSetup setup, TextWriter output, CancellationToken cancellationToken = default)
    {
        var settings = AnswerSettings.Preregistered;
        var plan = AnswerEvalRunner.Plan(setup.Questions);
        long inputTokens = 0;
        var called = 0;
        foreach (var answer in plan)
        {
            var prepared = await AnswerEvalRunner.PrepareAsync(setup.KnowledgeBases.For(answer), answer, settings, cancellationToken);
            var characters = prepared.Messages.Sum(m => m.Text.Length);
            var tokens = (characters + CharactersPerToken - 1) / CharactersPerToken;
            inputTokens += tokens;
            called += prepared.Messages.Count == 0 ? 0 : 1;
            output.WriteLine(
                $"{answer.Question.Id} {answer.Mode} ({answer.Question.Client}): {prepared.Sources.Count} sources, "
                + $"{characters} characters, ~{tokens} tokens"
                + (prepared.Sources.Count == 0 ? ", model not called" : $": {string.Join(", ", prepared.Sources.Select(s => s.Id))}"));
        }

        var cost = (inputTokens * Model.InputPricePerMillion + (long)called * AssumedOutputTokens * Model.OutputPricePerMillion) / 1_000_000m;
        output.WriteLine();
        output.WriteLine($"{plan.Count} answers ({called} call the model) with {Model.Name}, one at a time.");
        output.WriteLine(Invariant(
            $"Estimated cost: ${cost:0.0000} = ~{inputTokens} input tokens at ${Model.InputPricePerMillion}/M + {AssumedOutputTokens} output tokens per answer at ${Model.OutputPricePerMillion}/M."));
        output.WriteLine($"Assumptions: input tokens are characters / {CharactersPerToken}; every answer is {AssumedOutputTokens} output tokens. Nothing was sent.");
        return new DryRunSummary(plan.Count, inputTokens, cost);
    }

    /// <summary>
    /// Sends <see cref="CheckMessage"/> through the real gateway with the pinned routing and prints what came back:
    /// the model, the provider that served it, tokens and cost. It confirms the routing works before anything is frozen.
    /// </summary>
    public static async Task CheckAsync(
        IChatClient chat, ChatModel model, AnswerSettings settings, TextWriter output, TimeProvider time, CancellationToken cancellationToken = default)
    {
        var gateway = new ChatGateway(chat, model, settings, time);
        var text = new System.Text.StringBuilder();
        Finished? finished = null;
        await foreach (var update in gateway.StreamAsync([new ChatMessage(ChatRole.User, CheckMessage)], cancellationToken))
        {
            if (update is TextDelta delta) text.Append(delta.Text);
            if (update is Finished f) finished = f;
        }

        if (finished is null)
        {
            // The gateway always ends with Finished; without it nothing below can be trusted.
            throw new ChatModelException("The connectivity check ended without a finished answer, so model, provider and cost are unknown. Try again.");
        }

        var usage = finished.Usage;
        output.WriteLine($"Model: {model.Name}");
        output.WriteLine($"Routing: only {string.Join(", ", model.Provider.Only ?? [])}, fallbacks {(model.Provider.AllowFallbacks == true ? "allowed" : "off")}, data collection {model.Provider.DataCollection}");
        output.WriteLine($"Provider: {finished.Provider ?? "(not reported)"}");
        output.WriteLine($"Generation: {finished.GenerationId ?? "(not reported)"}");
        output.WriteLine($"Reply: {text}");
        output.WriteLine($"Tokens: {usage.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} in, {usage.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} out");
        output.WriteLine(Invariant($"Cost: ${usage.CostUsd ?? 0m:0.######} ({usage.Source?.ToString().ToLowerInvariant() ?? "not reported"})"));
        output.WriteLine(Invariant($"Time: first token {finished.FirstToken.TotalMilliseconds:0} ms, total {finished.Total.TotalMilliseconds:0} ms"));
    }

    /// <summary>
    /// The pre-registered run: checks the repository against the freeze commit (<see cref="Preregistration.Verify"/>),
    /// then answers every planned question once and writes answer-runs/&lt;model slug&gt;/. A stopped run is resumed by
    /// running the same command again from the same commit.
    /// </summary>
    public static async Task<RunReport> RunAsync(
        EvalPaths paths, string preregistrationCommit, IChatClient chat, string baseUrl, TextWriter output,
        CancellationToken cancellationToken = default)
    {
        var runFolder = $"{EvalPaths.RunsFolderName}/{Model.Slug}";
        var runCommit = Preregistration.Verify(paths.RepoRoot, preregistrationCommit, runFolder);
        output.WriteLine($"Pre-registered in {preregistrationCommit}; running from {runCommit}.");
        return await RunAllAsync(EvalSetup.Load(paths), chat, Model, AnswerSettings.Preregistered, preregistrationCommit, runCommit,
            baseUrl, paths.Full(runFolder), output, TimeProvider.System, cancellationToken);
    }

    /// <summary>
    /// Answers every planned question in order, one at a time, writing each result as it comes in, then prints the
    /// metrics, the gates, cost and latency. If <paramref name="runFolder"/> already holds a stopped run, it is resumed:
    /// only when its settings.json matches this run exactly (commits included) and its results are an exact prefix of
    /// the plan; answered questions are never asked again. A complete run is never replaced (plan 8.5). The run stops,
    /// to be resumed later, after <see cref="MaxConsecutiveFailures"/> model failures in a row (an outage: those answers
    /// are discarded and asked again) or on cancellation (the answer in flight is not written). A failure followed by
    /// a success is kept as a measured outcome.
    /// </summary>
    public static async Task<RunReport> RunAllAsync(
        EvalSetup setup,
        IChatClient chat,
        ChatModel model,
        AnswerSettings settings,
        string preregistrationCommit,
        string runCommit,
        string baseUrl,
        string runFolder,
        TextWriter output,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        var plan = AnswerEvalRunner.Plan(setup.Questions);
        var settingsPath = Path.Combine(runFolder, AnswerRunFiles.SettingsFile);
        var resultsPath = Path.Combine(runFolder, AnswerRunFiles.ResultsFile);
        var expected = AnswerRunFiles.SettingsFor(
            model, settings, setup.QuestionFileHashes, setup.Hybrid, baseUrl, plan.Count, time.GetUtcNow(), preregistrationCommit, runCommit);

        var results = Resume(plan, expected, settingsPath, resultsPath, output, out var runSettings).ToList();
        Directory.CreateDirectory(runFolder);
        AnswerRunFiles.WriteSettings(settingsPath, runSettings);

        var runner = new AnswerEvalRunner(chat, model, settings, time);
        string? stopped = null;

        // Failures in a row are held back: if a success follows, they were the model's own failures and are written as
        // measured outcomes; if the streak reaches the stop, it was an outage, and those questions are asked again on resume.
        var streak = new List<AnswerResult>();
        await using (var writer = new StreamWriter(resultsPath, append: true))
        {
            for (var i = results.Count; i < plan.Count; i++)
            {
                var answer = plan[i];
                AnswerResult result;
                try
                {
                    result = await runner.AnswerAsync(setup.KnowledgeBases.For(answer), answer, cancellationToken);
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    stopped = "Cancelled.";
                    break;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    // A failure caused by tearing down the call on Ctrl+C is not the model's: nothing is written.
                    stopped = "Cancelled.";
                    break;
                }

                output.WriteLine(
                    $"[{i + 1}/{plan.Count}] {answer.Question.Id} {answer.Mode}: "
                    + (result.Error ?? (result.Refused ? "refused" : $"{result.ValidCitations.Count} valid citations"))
                    + (result.TotalMs is { } ms ? $", {ms} ms" : ""));

                if (result.Error is not null)
                {
                    streak.Add(result);
                    if (streak.Count >= MaxConsecutiveFailures)
                    {
                        stopped = $"Stopped after {MaxConsecutiveFailures} model failures in a row (last: {result.Error}); the model or "
                            + $"OpenRouter looks unavailable. Those {streak.Count} answers were not saved and will be asked again.";
                        break;
                    }

                    continue;
                }

                foreach (var held in streak.Append(result))
                {
                    AnswerRunFiles.AppendResult(writer, held);
                    results.Add(held);
                }

                streak.Clear();
            }

            // The plan ended on a short streak that never reached the stop: those are measured outcomes too.
            if (stopped is null)
            {
                foreach (var held in streak)
                {
                    AnswerRunFiles.AppendResult(writer, held);
                    results.Add(held);
                }
            }
        }

        var complete = results.Count == plan.Count;
        var metrics = AnswerMetrics.Compute(results, setup.Questions);
        output.WriteLine();
        if (!complete)
        {
            output.WriteLine($"{stopped} {results.Count} of {plan.Count} answers are saved in {resultsPath}.");
            output.WriteLine("The run is incomplete. Run the same command again from the same commit to resume; answered questions are not asked again.");
            output.WriteLine();
            output.WriteLine($"Metrics so far (incomplete: {results.Count}/{plan.Count} answers):");
        }

        output.Write(AnswerMetrics.FormatTable(metrics));
        output.WriteLine();
        foreach (var gate in metrics.SelectMany(m => AnswerMetrics.Gates(m, AnswerGates.Preregistered)))
        {
            output.WriteLine($"{(gate.Passed ? "PASS" : "MISS")} {gate.Mode}: {gate.Name}: {gate.Measured} (gate {gate.Threshold})"
                + (complete ? "" : " (incomplete)"));
        }

        output.WriteLine($"Failed answers recorded: {results.Count(r => r.Error is not null)} of {results.Count}.");
        output.WriteLine(Invariant($"Total cost of the run: ${results.Sum(r => r.CostUsd ?? 0m):0.0000} for {results.Count} answers."));
        output.WriteLine($"Wrote {settingsPath} and {resultsPath}.");
        return new RunReport(metrics, complete, results.Count, plan.Count);
    }

    /// <summary>A run stops after this many model failures in a row: an outage, not a bad answer.</summary>
    public const int MaxConsecutiveFailures = 3;

    // The results already saved for this run, after checking they belong to it. A fresh run has none.
    private static IReadOnlyList<AnswerResult> Resume(
        IReadOnlyList<PlannedAnswer> plan, AnswerRunSettings expected, string settingsPath, string resultsPath, TextWriter output,
        out AnswerRunSettings runSettings)
    {
        runSettings = expected;
        if (!File.Exists(settingsPath))
        {
            if (File.Exists(resultsPath))
            {
                throw new InvalidOperationException($"'{resultsPath}' exists without its settings.json, so it can't be resumed. Look at it before doing anything else.");
            }

            return [];
        }

        var stored = AnswerRunFiles.ReadSettings(settingsPath);
        var differences = AnswerRunFiles.Differences(stored, expected);
        if (differences.Count > 0)
        {
            throw new InvalidOperationException(
                $"'{settingsPath}' is from a different run ({string.Join(", ", differences)} differ), so it can't be resumed. "
                + "Resume from the commit it was started from; a new model or prompt is a new pre-registration with its own folder.");
        }

        var results = File.Exists(resultsPath) ? AnswerRunFiles.ReadResults(resultsPath) : [];
        if (results.Count > plan.Count
            || results.Select(r => (r.QuestionId, r.Mode)).Where((r, i) => r != (plan[i].Question.Id, plan[i].Mode)).Any())
        {
            throw new InvalidOperationException($"'{resultsPath}' is not the start of this run's plan, so it can't be resumed. Look at it by hand.");
        }

        if (results.Count == plan.Count)
        {
            throw new InvalidOperationException(
                $"'{resultsPath}' already holds the complete run. A run is made once; a new model or prompt is a new pre-registration with its own folder.");
        }

        runSettings = stored with { Resumes = stored.Resumes + 1 };
        output.WriteLine($"Resuming: {results.Count} of {plan.Count} answers are already saved; asking the other {plan.Count - results.Count}.");
        return results;
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
