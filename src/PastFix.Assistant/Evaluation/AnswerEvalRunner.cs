using System.Text;
using Microsoft.Extensions.AI;
using PastFix.Core;

namespace PastFix.Assistant.Evaluation;

/// <summary>One answer of a run: a question, in one search mode.</summary>
public sealed record PlannedAnswer(EvalQuestion Question, string Mode);

/// <summary>What <see cref="CitationFilter"/> makes of a whole raw text.</summary>
public sealed record FilteredAnswer(string Text, IReadOnlyList<string> RawCitations, IReadOnlyList<string> ValidCitations, bool Refused);

/// <summary>The retrieved sources of one planned answer and the messages built from them (none when nothing was found).</summary>
public sealed record PreparedEvalAnswer(IReadOnlyList<Source> Sources, IReadOnlyList<ChatMessage> Messages);

/// <summary>
/// Answers the evaluation's questions through the same pieces the answer endpoint uses: retrieval
/// (<see cref="KnowledgeBase.RetrieveAsync"/>, with the client guard), <see cref="AnswerPrompt"/>, <see cref="ChatGateway"/>
/// and <see cref="CitationFilter"/>. It records no usage row. One answer at a time, so latency isn't distorted by
/// the run's own concurrency.
/// </summary>
public sealed class AnswerEvalRunner(IChatClient chat, ChatModel model, AnswerSettings settings, TimeProvider time)
{
    public const string KeywordMode = "keyword";
    public const string HybridMode = "hybrid";

    private readonly ChatGateway _gateway = new(chat, model, settings, time);

    /// <summary>
    /// The answers of a run, in order (plan 8.3): every answerable and unanswerable question in keyword mode, then in
    /// hybrid mode, then the injection cases in keyword mode only (their planted text has no vector).
    /// </summary>
    public static IReadOnlyList<PlannedAnswer> Plan(IReadOnlyList<EvalQuestion> questions)
    {
        var asked = questions.Where(q => q.Set != QuestionSet.Injection).ToList();
        return
        [
            .. asked.Select(q => new PlannedAnswer(q, KeywordMode)),
            .. asked.Select(q => new PlannedAnswer(q, HybridMode)),
            .. questions.Where(q => q.Set == QuestionSet.Injection).Select(q => new PlannedAnswer(q, KeywordMode))
        ];
    }

    /// <summary>Retrieval and the prompt, exactly as the endpoint prepares an answer. Nothing is sent.</summary>
    public static async Task<PreparedEvalAnswer> PrepareAsync(
        KnowledgeBase knowledgeBase, PlannedAnswer answer, AnswerSettings settings, CancellationToken cancellationToken = default)
    {
        var question = answer.Question;
        var retrieved = await knowledgeBase.RetrieveAsync(question.Client, question.Question, settings.RetrievalLimits, cancellationToken);
        return new PreparedEvalAnswer(
            retrieved.Sources,
            retrieved.Sources.Count == 0 ? [] : AnswerPrompt.Build(retrieved.Client, retrieved.Sources, question.Question));
    }

    /// <summary>Runs a whole raw text through a fresh <see cref="CitationFilter"/>, as CI does to check stored answers.</summary>
    public static FilteredAnswer Filter(IReadOnlyCollection<string> sentIds, string rawText)
    {
        var filter = new CitationFilter(sentIds);
        _ = filter.Push(rawText).ToList();
        _ = filter.Complete().ToList();
        return new FilteredAnswer(filter.FilteredText, [.. filter.RawCitations], [.. filter.ValidCitations], filter.Refused);
    }

    /// <summary>
    /// One answer, start to end. A model failure or timeout is recorded in <see cref="AnswerResult.Error"/> and the run
    /// goes on; anything else (including the caller's cancellation) stops the run.
    /// </summary>
    public async Task<AnswerResult> AnswerAsync(KnowledgeBase knowledgeBase, PlannedAnswer answer, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareAsync(knowledgeBase, answer, settings, cancellationToken);
        var sent = prepared.Sources.Select(s => s.Id).ToList();
        var result = new AnswerResult
        {
            QuestionId = answer.Question.Id,
            Client = answer.Question.Client,
            Mode = answer.Mode,
            Question = answer.Question.Question,
            SourcesSent = sent
        };

        if (sent.Count == 0)
        {
            // As the endpoint does: with nothing to cite, the model isn't called and the answer counts as a refusal.
            return result with { FilteredText = AnswerService.NoSourcesMessage, Refused = true, CostUsd = 0m };
        }

        var raw = new StringBuilder();
        Finished? finished = null;
        Progress? progress = null;
        string? error = null;
        try
        {
            await foreach (var update in _gateway.StreamAsync(prepared.Messages, cancellationToken))
            {
                switch (update)
                {
                    case TextDelta delta:
                        raw.Append(delta.Text);
                        break;
                    case Progress p:
                        progress = p;
                        break;
                    case Finished f:
                        finished = f;
                        break;
                }
            }
        }
        catch (ChatTimeoutException)
        {
            error = AnswerErrorCodes.Timeout;
        }
        catch (ChatModelException)
        {
            error = AnswerErrorCodes.ModelUnavailable;
        }

        var filtered = Filter(sent, raw.ToString());
        var usage = finished?.Usage ?? progress?.Usage ?? new ChatUsage(null, null, null, null);
        return result with
        {
            RawText = raw.ToString(),
            FilteredText = filtered.Text,
            RawCitations = filtered.RawCitations,
            ValidCitations = filtered.ValidCitations,
            Refused = filtered.Refused,
            Truncated = finished?.FinishReason == "length",
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            CostUsd = usage.CostUsd,
            CostSource = usage.Source?.ToString().ToLowerInvariant(),
            FirstTokenMs = Milliseconds(finished?.FirstToken ?? progress?.FirstToken),
            TotalMs = Milliseconds(finished?.Total),
            Provider = finished?.Provider ?? progress?.Provider,
            GenerationId = finished?.GenerationId ?? progress?.GenerationId,
            Error = error
        };
    }

    private static int? Milliseconds(TimeSpan? time) => time is null ? null : (int)Math.Round(time.Value.TotalMilliseconds);
}
