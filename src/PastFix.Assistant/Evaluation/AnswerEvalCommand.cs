using System.Globalization;
using Microsoft.Extensions.AI;

namespace PastFix.Assistant.Evaluation;

/// <summary>Everything a run reads: the questions, the knowledge bases to search, and the question files' hashes.</summary>
public sealed record EvalSetup(
    IReadOnlyList<EvalQuestion> Questions,
    EvalKnowledgeBases KnowledgeBases,
    IReadOnlyDictionary<string, string> QuestionFileHashes)
{
    /// <summary>The real setup from the repo. Hybrid mode needs the stored question vectors of <see cref="EvalKnowledgeBases.HybridModel"/>.</summary>
    public static EvalSetup Load(EvalPaths paths) => new(
        EvalQuestions.All(paths),
        EvalKnowledgeBases.Load(paths, EvalQuestions.LoadInjection(paths.InjectionCases)),
        EvalQuestions.FileHashes(paths));
}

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

        var usage = finished!.Usage;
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
    /// then answers every planned question once and writes answer-runs/&lt;model slug&gt;/.
    /// </summary>
    public static async Task<IReadOnlyList<ModeMetrics>> RunAsync(
        EvalPaths paths, string preregistrationCommit, IChatClient chat, TextWriter output, CancellationToken cancellationToken = default)
    {
        var runCommit = Preregistration.Verify(paths.RepoRoot, preregistrationCommit);
        output.WriteLine($"Pre-registered in {preregistrationCommit}; running from {runCommit}.");
        return await RunAllAsync(EvalSetup.Load(paths), chat, Model, AnswerSettings.Preregistered, preregistrationCommit, runCommit,
            Path.Combine(paths.RunsFolder, Model.Slug), output, TimeProvider.System, cancellationToken);
    }

    /// <summary>
    /// Answers every planned question in order, one at a time, writing each result as it comes in, then prints the
    /// metrics, the gates, cost and latency. Refuses to start if <paramref name="runFolder"/> already has results:
    /// a published run is never replaced (plan 8.5).
    /// </summary>
    public static async Task<IReadOnlyList<ModeMetrics>> RunAllAsync(
        EvalSetup setup,
        IChatClient chat,
        ChatModel model,
        AnswerSettings settings,
        string preregistrationCommit,
        string runCommit,
        string runFolder,
        TextWriter output,
        TimeProvider time,
        CancellationToken cancellationToken = default)
    {
        var resultsPath = Path.Combine(runFolder, AnswerRunFiles.ResultsFile);
        if (File.Exists(resultsPath))
        {
            throw new InvalidOperationException(
                $"'{resultsPath}' already exists. A run is made once; a new model or prompt is a new pre-registration with its own folder.");
        }

        var plan = AnswerEvalRunner.Plan(setup.Questions);
        Directory.CreateDirectory(runFolder);
        AnswerRunFiles.WriteSettings(
            Path.Combine(runFolder, AnswerRunFiles.SettingsFile),
            AnswerRunFiles.SettingsFor(model, settings, setup.QuestionFileHashes, plan.Count, time.GetUtcNow(), preregistrationCommit, runCommit));

        var runner = new AnswerEvalRunner(chat, model, settings, time);
        var results = new List<AnswerResult>();
        await using (var writer = new StreamWriter(resultsPath, append: false))
        {
            foreach (var (answer, i) in plan.Select((a, i) => (a, i)))
            {
                var result = await runner.AnswerAsync(setup.KnowledgeBases.For(answer), answer, cancellationToken);
                AnswerRunFiles.AppendResult(writer, result);
                results.Add(result);
                output.WriteLine(
                    $"[{i + 1}/{plan.Count}] {answer.Question.Id} {answer.Mode}: "
                    + (result.Error ?? (result.Refused ? "refused" : $"{result.ValidCitations.Count} valid citations"))
                    + (result.TotalMs is { } ms ? $", {ms} ms" : ""));
            }
        }

        var metrics = AnswerMetrics.Compute(results, setup.Questions);
        output.WriteLine();
        output.Write(AnswerMetrics.FormatTable(metrics));
        output.WriteLine();
        foreach (var gate in metrics.SelectMany(m => AnswerMetrics.Gates(m, AnswerGates.Preregistered)))
        {
            output.WriteLine($"{(gate.Passed ? "PASS" : "MISS")} {gate.Mode}: {gate.Name}: {gate.Measured} (gate {gate.Threshold})");
        }

        output.WriteLine(Invariant($"Total cost of the run: ${results.Sum(r => r.CostUsd ?? 0m):0.0000} for {results.Count} answers."));
        output.WriteLine($"Wrote {Path.Combine(runFolder, AnswerRunFiles.SettingsFile)} and {resultsPath}.");
        return metrics;
    }

    private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
