using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using PastFix.Core;

namespace PastFix.Assistant;

/// <summary>
/// An answer that is ready to stream: retrieved, its prompt built and its usage row started. Nothing has been sent to
/// the model yet. <paramref name="Messages"/> is empty when nothing was retrieved (the model is not called).
/// </summary>
public sealed record PreparedAnswer(
    Guid AnswerId,
    ClientInfo Client,
    string SearchMode,
    IReadOnlyList<Source> Sources,
    IReadOnlyList<ChatMessage> Messages);

/// <summary>Thrown before an answer starts when it can't be given at all (no key, or usage can't be recorded): a 503.</summary>
public sealed class AnswersUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Answers one question for one client in two parts. <see cref="PrepareAsync"/> does everything that can still fail
/// with a problem response: the client guard, retrieval (hybrid embedding failures throw here), the prompt and the
/// usage row. <see cref="StreamAsync"/> then sends the sources, calls the model through <see cref="ChatGateway"/>,
/// filters the citations and always ends with one <c>done</c> or one <c>error</c>; it never throws, and it finishes
/// the usage row however the answer ends.
/// </summary>
public sealed class AnswerService
{
    /// <summary>The longest question accepted, the same as the search routes' query limit.</summary>
    public const int MaxQuestionLength = 1000;

    /// <summary>The answer when nothing was retrieved. The model isn't called: it would have nothing to cite.</summary>
    public const string NoSourcesMessage =
        "No runbook section or past ticket of this client matches the question, so there is nothing to answer from. "
        + "Try different words, or check that the right client is selected.";

    public const string ModelUnavailableMessage = "The model could not finish this answer. Try again in a minute.";

    public const string InternalMessage = "Something went wrong while writing this answer. Try again.";

    public const string UsageUnavailableMessage =
        "Answers are unavailable because usage can't be recorded right now. Try again in a minute; if it keeps "
        + "happening, check the database.";

    private readonly ChatGateway _gateway;
    private readonly ChatModel _model;
    private readonly AnswerSettings _settings;
    private readonly IAnswerUsageRecorder _usage;
    private readonly TimeProvider _time;
    private readonly ILogger<AnswerService> _logger;

    public AnswerService(
        IChatClient chat,
        ChatModel model,
        AnswerSettings settings,
        IAnswerUsageRecorder usage,
        TimeProvider time,
        ILogger<AnswerService> logger)
    {
        _gateway = new ChatGateway(chat, model, settings, time);
        _model = model;
        _settings = settings;
        _usage = usage;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Steps 2 to 5 of an answer, in order: the client guard (inside retrieval, before anything is searched or
    /// embedded), retrieval from <paramref name="knowledgeBase"/>, the prompt, and the usage row. Throws
    /// <see cref="ClientAccessException"/>, <see cref="SearchUnavailableException"/> or
    /// <see cref="AnswersUnavailableException"/>; in each case the model has not been called.
    /// </summary>
    /// <param name="knowledgeBase">The knowledge base of the request's search mode.</param>
    /// <param name="searchMode">"keyword" or "hybrid", for the sources event and the usage row.</param>
    public async Task<PreparedAnswer> PrepareAsync(
        KnowledgeBase knowledgeBase, string searchMode, string? clientId, string question, CancellationToken cancellationToken)
    {
        var retrieved = await knowledgeBase.RetrieveAsync(clientId, question, _settings.RetrievalLimits, cancellationToken);
        var messages = retrieved.Sources.Count == 0
            ? []
            : AnswerPrompt.Build(retrieved.Client, retrieved.Sources, question);
        var answer = new PreparedAnswer(Guid.CreateVersion7(), retrieved.Client, searchMode, retrieved.Sources, messages);

        try
        {
            await _usage.StartAsync(
                new AnswerStarted(answer.AnswerId, answer.Client.Id, _time.GetUtcNow(), searchMode, _model.Name,
                    answer.Sources.Count, ModelCalled: answer.Sources.Count > 0),
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Every answer may cost money, so none starts without its usage row.
            _logger.LogError(ex, "Could not start the usage row of answer {AnswerId}.", answer.AnswerId);
            throw new AnswersUnavailableException(UsageUnavailableMessage, ex);
        }

        return answer;
    }

    /// <summary>
    /// Steps 6 and 7: the events of a prepared answer. Never throws. When <paramref name="cancellationToken"/> is
    /// cancelled (the browser went away) the model call is cancelled and the stream just ends. The usage row is
    /// finished in all cases, with <see cref="CancellationToken.None"/>.
    /// </summary>
    public async IAsyncEnumerable<AnswerEvent> StreamAsync(
        PreparedAnswer answer, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var outcome = new Outcome(_time.GetTimestamp());
        IAsyncEnumerator<GatewayUpdate>? updates = null;
        try
        {
            yield return new SourcesEvent(answer.AnswerId, answer.SearchMode, answer.Sources.Select(ToRef).ToList());

            if (answer.Sources.Count == 0)
            {
                outcome.CompleteWithoutModel();
                yield return new DeltaEvent(NoSourcesMessage);
                yield return new UsageEvent(_model.Name, 0, 0, 0m, Name(CostSource.Estimate));
                yield return new DoneEvent(Refused: true, Truncated: false, DroppedCitations: 0, FirstTokenMs: 0, TotalMs: 0);
                yield break;
            }

            var filter = new CitationFilter(answer.Sources.Select(s => s.Id).ToList());
            outcome.Filter = filter;
            updates = _gateway.StreamAsync(answer.Messages, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                var (events, end) = await NextAsync(answer, updates, filter, outcome, cancellationToken);
                foreach (var e in events)
                {
                    yield return e;
                }

                if (end)
                {
                    yield break;
                }
            }
        }
        finally
        {
            if (updates is not null)
            {
                try
                {
                    await updates.DisposeAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Closing the model stream of answer {AnswerId} failed.", answer.AnswerId);
                }
            }

            await FinishAsync(answer, outcome, cancellationToken.IsCancellationRequested);
        }
    }

    // One step of the model stream, turned into events. Every exception ends the answer here, so the iterator above
    // never has to catch (it can't yield inside a catch).
    private async Task<(IReadOnlyList<AnswerEvent> Events, bool End)> NextAsync(
        PreparedAnswer answer, IAsyncEnumerator<GatewayUpdate> updates, CitationFilter filter, Outcome outcome,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!await updates.MoveNextAsync())
            {
                throw new InvalidOperationException("The chat gateway ended without a Finished update.");
            }

            switch (updates.Current)
            {
                case TextDelta delta:
                    return (ToEvents(filter.Push(delta.Text)), false);
                case Finished finished:
                    var events = ToEvents(filter.Complete()).ToList();
                    outcome.Complete(finished);
                    var usage = finished.Usage;
                    events.Add(new UsageEvent(_model.Name, usage.InputTokens, usage.OutputTokens, usage.CostUsd, Name(usage.Source)));
                    events.Add(new DoneEvent(filter.Refused, outcome.Truncated, filter.DroppedCount,
                        Milliseconds(finished.FirstToken), Milliseconds(finished.Total)));
                    return (events, true);
                default:
                    throw new InvalidOperationException($"Unexpected gateway update {updates.Current.GetType().Name}.");
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // The browser went away: whatever the model call threw on the way out, nobody is listening for an event.
            outcome.Cancel();
            return ([], true);
        }
        catch (ChatTimeoutException ex)
        {
            _logger.LogWarning("Answer {AnswerId} timed out: {Message}", answer.AnswerId, ex.Message);
            return (Fail(outcome, AnswerErrorCodes.Timeout, $"{ex.Message} Try again."), true);
        }
        catch (ChatModelException ex)
        {
            _logger.LogWarning(ex, "The model could not finish answer {AnswerId}.", answer.AnswerId);
            return (Fail(outcome, AnswerErrorCodes.ModelUnavailable, ModelUnavailableMessage), true);
        }
        catch (Exception ex)
        {
            // Includes a TaskCanceledException from an HTTP timeout, which is not the caller's cancellation.
            _logger.LogError(ex, "Answer {AnswerId} failed.", answer.AnswerId);
            return (Fail(outcome, AnswerErrorCodes.Internal, InternalMessage), true);
        }
    }

    private static IReadOnlyList<AnswerEvent> Fail(Outcome outcome, string code, string message)
    {
        outcome.Fail(code);
        return [new ErrorEvent(code, message)];
    }

    // Consecutive text outputs become one delta; a citation event follows the text that cited it.
    private static IReadOnlyList<AnswerEvent> ToEvents(IEnumerable<FilterOutput> outputs)
    {
        var events = new List<AnswerEvent>();
        var text = new StringBuilder();

        void FlushText()
        {
            if (text.Length > 0)
            {
                events.Add(new DeltaEvent(text.ToString()));
                text.Clear();
            }
        }

        foreach (var output in outputs)
        {
            switch (output)
            {
                case FilterOutput.Text t:
                    text.Append(t.Value);
                    break;
                case FilterOutput.Cited c:
                    FlushText();
                    events.Add(new CitationEvent(c.Id));
                    break;
            }
        }

        FlushText();
        return events;
    }

    private async Task FinishAsync(PreparedAnswer answer, Outcome outcome, bool cancelled)
    {
        var end = outcome.ToEnd(_time, cancelled);
        try
        {
            await _usage.FinishAsync(answer.AnswerId, end, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The answer has been sent; the row stays 'started', which still shows that money may have been spent.
            _logger.LogError(ex, "Could not finish the usage row of answer {AnswerId} ({Status}).", answer.AnswerId, end.Status);
        }
    }

    private static SourceRef ToRef(Source source) => source.Kind == SourceKind.Runbook
        ? new SourceRef(source.Id, "runbook", source.Title, source.Heading, source.RunbookId, null)
        : new SourceRef(source.Id, "ticket", source.Title, null, null, source.TicketId);

    private static string? Name(CostSource? source) => source?.ToString().ToLowerInvariant();

    private static int Milliseconds(TimeSpan time) => (int)Math.Round(time.TotalMilliseconds);

    /// <summary>What the usage row needs to know about how the answer went.</summary>
    private sealed class Outcome(long started)
    {
        private AnswerStatus? _status;
        private Finished? _finished;
        private string? _errorCode;
        private bool _modelCalled = true;

        public CitationFilter? Filter { get; set; }

        public bool Truncated => _finished?.FinishReason == "length";

        public void CompleteWithoutModel()
        {
            _status = AnswerStatus.Completed;
            _modelCalled = false;
        }

        public void Complete(Finished finished)
        {
            _status = AnswerStatus.Completed;
            _finished = finished;
        }

        public void Cancel() => _status = AnswerStatus.Cancelled;

        public void Fail(string code)
        {
            _status = AnswerStatus.Failed;
            _errorCode = code;
        }

        public AnswerFinished ToEnd(TimeProvider time, bool cancelled)
        {
            // No status means the stream was abandoned before it ended: by the browser, or by an error writing it.
            var status = _status ?? (cancelled ? AnswerStatus.Cancelled : AnswerStatus.Failed);
            var errorCode = _status is null && !cancelled ? AnswerErrorCodes.Internal : _errorCode;
            var total = Milliseconds(time.GetElapsedTime(started));

            if (!_modelCalled)
            {
                return new AnswerFinished(time.GetUtcNow(), status, new ChatUsage(0, 0, 0m, CostSource.Estimate), null, null,
                    Refused: true, Truncated: false, CitationsValid: 0, CitationsDropped: 0, FirstTokenMs: 0, TotalMs: 0, null);
            }

            var finished = _finished;
            return new AnswerFinished(
                time.GetUtcNow(),
                status,
                finished?.Usage ?? new ChatUsage(null, null, null, null),
                finished?.Provider,
                finished?.GenerationId,
                Refused: finished is null ? null : Filter?.Refused,
                Truncated: finished is null ? null : Truncated,
                CitationsValid: Filter?.ValidCitations.Count,
                CitationsDropped: Filter?.DroppedCount,
                FirstTokenMs: finished is null ? null : Milliseconds(finished.FirstToken),
                TotalMs: finished is null ? total : Milliseconds(finished.Total),
                errorCode);
        }
    }
}
