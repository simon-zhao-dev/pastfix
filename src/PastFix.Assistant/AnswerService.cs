using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using PastFix.Core;

namespace PastFix.Assistant;

/// <summary>
/// An answer that is ready to stream: retrieved, its prompt built and its usage row started. Nothing has been sent to
/// the model yet. <paramref name="Messages"/> is empty when nothing was retrieved (the model is not called).
/// <paramref name="Started"/> is the <see cref="TimeProvider"/> timestamp of the start of preparation: total time runs
/// from there to the last event. <paramref name="ForeignTicketPrefixes"/> are the other clients' ticket ID prefixes,
/// for <see cref="ForeignIdGuard"/>.
/// </summary>
public sealed record PreparedAnswer(
    Guid AnswerId,
    ClientInfo Client,
    string SearchMode,
    IReadOnlyList<Source> Sources,
    IReadOnlyList<ChatMessage> Messages,
    long Started,
    IReadOnlySet<string> ForeignTicketPrefixes)
{
    // Whoever flips this first owns finishing the usage row: the stream, or AbandonAsync when it never ran.
    // Held by reference, so a copy made with `with` shares it and the row is still finished once.
    private readonly Claim _claim = new();

    internal bool TryClaim() => _claim.TryTake();

    private sealed class Claim
    {
        private int _taken;

        public bool TryTake() => Interlocked.Exchange(ref _taken, 1) == 0;
    }
}

/// <summary>Thrown before an answer starts when it can't be given at all (no key, or usage can't be recorded): a 503.</summary>
public sealed class AnswersUnavailableException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Answers one question for one client in two parts. <see cref="PrepareAsync"/> does everything that can still fail
/// with a problem response: the client guard, retrieval (hybrid embedding failures throw here), the prompt and the
/// usage row. <see cref="StreamAsync"/> then sends the sources, calls the model through <see cref="ChatGateway"/>,
/// filters the citations (<see cref="CitationFilter"/>, then <see cref="ForeignIdGuard"/> on its text) and always ends
/// with one <c>done</c> or one <c>error</c>; it never throws, and it finishes the usage row however the answer ends.
/// </summary>
public sealed partial class AnswerService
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
        var started = _time.GetTimestamp();
        var retrieved = await knowledgeBase.RetrieveAsync(clientId, question, _settings.RetrievalLimits, cancellationToken);
        var messages = retrieved.Sources.Count == 0
            ? []
            : AnswerPrompt.Build(retrieved.Client, retrieved.Sources, question);
        var answer = new PreparedAnswer(
            Guid.CreateVersion7(), retrieved.Client, searchMode, retrieved.Sources, messages, started,
            knowledgeBase.ForeignTicketPrefixes(retrieved.Client.Id));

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
        if (!answer.TryClaim())
        {
            // Already abandoned: its usage row is finished and nobody is listening.
            yield break;
        }

        var outcome = new Outcome(answer.Started, _time);
        IAsyncEnumerator<GatewayUpdate>? updates = null;
        try
        {
            var (events, end, text) = Begin(answer, outcome, cancellationToken, ref updates);
            foreach (var e in events)
            {
                yield return e;
            }

            while (!end)
            {
                (events, end) = await NextAsync(answer, updates!, text!, outcome, cancellationToken);
                foreach (var e in events)
                {
                    yield return e;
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

    /// <summary>
    /// Finishes the usage row as cancelled when a prepared answer's stream never ran, for instance because the browser
    /// went away between <see cref="PrepareAsync"/> and the first event. The model was not called. Does nothing once
    /// <see cref="StreamAsync"/> has started (it finishes the row itself), and a later <see cref="StreamAsync"/> yields nothing.
    /// </summary>
    public async Task AbandonAsync(PreparedAnswer answer)
    {
        if (!answer.TryClaim())
        {
            return;
        }

        var outcome = new Outcome(answer.Started, _time);
        outcome.Cancel();
        await FinishAsync(answer, outcome, cancelled: true);
    }

    // The sources event and the start of the model call. Like NextAsync, it turns any exception into the last event.
    private (IReadOnlyList<AnswerEvent> Events, bool End, AnswerText? Text) Begin(
        PreparedAnswer answer, Outcome outcome, CancellationToken cancellationToken, ref IAsyncEnumerator<GatewayUpdate>? updates)
    {
        var events = new List<AnswerEvent>();
        try
        {
            events.Add(new SourcesEvent(answer.AnswerId, answer.SearchMode, answer.Sources.Select(ToRef).ToList()));
            if (answer.Sources.Count == 0)
            {
                var total = outcome.CompleteWithoutModel();
                events.Add(new DeltaEvent(NoSourcesMessage));
                events.Add(new UsageEvent(_model.Name, 0, 0, 0m, Name(CostSource.Estimate)));
                events.Add(new DoneEvent(Refused: true, Truncated: false, DroppedCitations: 0, RemovedIds: 0, FirstTokenMs: 0, TotalMs: total));
                return (events, true, null);
            }

            var sent = answer.Sources.Select(s => s.Id).ToList();
            var text = new AnswerText(new CitationFilter(sent), new ForeignIdGuard(answer.ForeignTicketPrefixes, sent));
            outcome.Text = text;
            updates = _gateway.StreamAsync(answer.Messages, cancellationToken).GetAsyncEnumerator(cancellationToken);
            return (events, false, text);
        }
        catch (Exception ex)
        {
            events.AddRange(Failed(answer, outcome, ex, cancellationToken));
            return (events, true, null);
        }
    }

    // One step of the model stream, turned into events. Every exception ends the answer here, so the iterator above
    // never has to catch (it can't yield inside a catch).
    private async Task<(IReadOnlyList<AnswerEvent> Events, bool End)> NextAsync(
        PreparedAnswer answer, IAsyncEnumerator<GatewayUpdate> updates, AnswerText text, Outcome outcome,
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
                case Progress progress:
                    outcome.Progress = progress;
                    return ([], false);
                case TextDelta delta:
                    return (ToEvents(text.Push(delta.Text)), false);
                case Finished finished:
                    var events = ToEvents(text.Complete()).ToList();
                    var total = outcome.Complete(finished);
                    var usage = finished.Usage;
                    events.Add(new UsageEvent(_model.Name, usage.InputTokens, usage.OutputTokens, usage.CostUsd, Name(usage.Source)));
                    events.Add(new DoneEvent(text.Filter.Refused, outcome.Truncated, text.Filter.DroppedCount,
                        text.Guard.RemovedCount, Milliseconds(finished.FirstToken), total));
                    return (events, true);
                default:
                    throw new InvalidOperationException($"Unexpected gateway update {updates.Current.GetType().Name}.");
            }
        }
        catch (Exception ex)
        {
            return (Failed(answer, outcome, ex, cancellationToken), true);
        }
    }

    // The last events of an answer that did not finish: none when the browser went away, else one error.
    private IReadOnlyList<AnswerEvent> Failed(PreparedAnswer answer, Outcome outcome, Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            // Whatever the model call threw on the way out, nobody is listening for an event.
            outcome.Cancel();
            return [];
        }

        switch (ex)
        {
            case ChatTimeoutException:
                _logger.LogWarning("Answer {AnswerId} timed out: {Message}", answer.AnswerId, ex.Message);
                return Fail(outcome, AnswerErrorCodes.Timeout, $"{ex.Message} Try again.");
            case ChatModelException:
                _logger.LogWarning(ex, "The model could not finish answer {AnswerId}.", answer.AnswerId);
                return Fail(outcome, AnswerErrorCodes.ModelUnavailable, ModelUnavailableMessage);
            default:
                // Includes a TaskCanceledException from an HTTP timeout, which is not the caller's cancellation.
                _logger.LogError(ex, "Answer {AnswerId} failed.", answer.AnswerId);
                return Fail(outcome, AnswerErrorCodes.Internal, InternalMessage);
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
        var end = outcome.ToEnd(cancelled);
        try
        {
            await _usage.FinishAsync(answer.AnswerId, answer.Client.Id, end, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The answer has been sent; the row stays 'started' until the next startup sweep marks it cancelled with
            // error_code 'abandoned'.
            _logger.LogError(ex, "Could not finish the usage row of answer {AnswerId} ({Status}).", answer.AnswerId, end.Status);
        }

        LogAnswerFinished(
            answer.AnswerId, answer.Client.Id, answer.SearchMode, end.Status, answer.Sources.Count, end.Usage.InputTokens,
            end.Usage.OutputTokens, end.Usage.CostUsd, end.FirstTokenMs, end.TotalMs, end.CitationsValid, end.CitationsDropped,
            end.ErrorCode, end.IdsRemoved);
    }

    // The one line per answer: ids, modes and counts only. Never the question, the answer, a source's text or the visitor.
    [LoggerMessage(
        EventId = 1, EventName = "AnswerFinished", Level = LogLevel.Information,
        Message = "Answer {AnswerId} finished: client {ClientId}, mode {Mode}, status {Status}, sources {Sources}, "
        + "tokens in {InputTokens} out {OutputTokens}, cost {CostUsd} USD, first token {FirstTokenMs} ms, total {TotalMs} ms, "
        + "citations valid {CitationsValid} dropped {CitationsDropped}, error {ErrorCode}, ids removed {IdsRemoved}")]
    private partial void LogAnswerFinished(
        Guid answerId, string clientId, string mode, AnswerStatus status, int sources, int? inputTokens, int? outputTokens,
        decimal? costUsd, int? firstTokenMs, int? totalMs, int? citationsValid, int? citationsDropped, string? errorCode,
        int? idsRemoved);

    private static SourceRef ToRef(Source source) => source.Kind == SourceKind.Runbook
        ? new SourceRef(source.Id, "runbook", source.Title, source.Heading, source.RunbookId, null)
        : new SourceRef(source.Id, "ticket", source.Title, null, null, source.TicketId);

    private static string? Name(CostSource? source) => source?.ToString().ToLowerInvariant();

    private static int Milliseconds(TimeSpan time) => (int)Math.Round(time.TotalMilliseconds);

    /// <summary>
    /// The answer text's two stages: the frozen M2 <see cref="CitationFilter"/>, then <see cref="ForeignIdGuard"/> (M3)
    /// on the text it lets through. Citation events pass the guard untouched. The published M2 run used the filter alone.
    /// </summary>
    private sealed class AnswerText(CitationFilter filter, ForeignIdGuard guard)
    {
        public CitationFilter Filter => filter;

        public ForeignIdGuard Guard => guard;

        public IReadOnlyList<FilterOutput> Push(string delta) => Guarded(filter.Push(delta));

        public IReadOnlyList<FilterOutput> Complete() => [.. Guarded(filter.Complete()), new FilterOutput.Text(guard.Complete())];

        // In order, once: the guard holds state across outputs.
        private List<FilterOutput> Guarded(IEnumerable<FilterOutput> outputs) =>
            outputs.Select(o => o is FilterOutput.Text t ? new FilterOutput.Text(guard.Push(t.Value)) : o).ToList();
    }

    /// <summary>
    /// What the usage row needs to know about how the answer went. Total time runs from the start of preparation to
    /// the last event (or to the end of the stream, when it was abandoned without one).
    /// </summary>
    private sealed class Outcome(long started, TimeProvider time)
    {
        private AnswerStatus? _status;
        private Finished? _finished;
        private string? _errorCode;
        private int? _totalMs;
        private bool _modelCalled = true;

        public AnswerText? Text { get; set; }

        private CitationFilter? Filter => Text?.Filter;

        /// <summary>The latest of what the gateway knew before it finished (or didn't).</summary>
        public Progress? Progress { get; set; }

        public bool Truncated => _finished?.FinishReason == "length";

        public int CompleteWithoutModel()
        {
            _modelCalled = false;
            return End(AnswerStatus.Completed);
        }

        public int Complete(Finished finished)
        {
            _finished = finished;
            return End(AnswerStatus.Completed);
        }

        public void Cancel() => End(AnswerStatus.Cancelled);

        public void Fail(string code)
        {
            _errorCode = code;
            End(AnswerStatus.Failed);
        }

        public AnswerFinished ToEnd(bool cancelled)
        {
            // No status means the stream was abandoned before it ended: by the browser, or by an error writing it.
            if (_status is null)
            {
                if (!cancelled)
                {
                    _errorCode = AnswerErrorCodes.Internal;
                }

                End(cancelled ? AnswerStatus.Cancelled : AnswerStatus.Failed);
            }

            if (!_modelCalled)
            {
                return new AnswerFinished(time.GetUtcNow(), _status!.Value, new ChatUsage(0, 0, 0m, CostSource.Estimate), null, null,
                    Refused: true, Truncated: false, CitationsValid: 0, CitationsDropped: 0, FirstTokenMs: 0, TotalMs: _totalMs, null,
                    IdsRemoved: 0);
            }

            var finished = _finished;
            var firstToken = finished?.FirstToken ?? Progress?.FirstToken;
            return new AnswerFinished(
                time.GetUtcNow(),
                _status!.Value,
                finished?.Usage ?? Progress?.Usage ?? new ChatUsage(null, null, null, null),
                finished?.Provider ?? Progress?.Provider,
                finished?.GenerationId ?? Progress?.GenerationId,
                Refused: finished is null ? null : Filter?.Refused,
                Truncated: finished is null ? null : Truncated,
                CitationsValid: Filter?.ValidCitations.Count,
                CitationsDropped: Filter?.DroppedCount,
                FirstTokenMs: firstToken is null ? null : Milliseconds(firstToken.Value),
                TotalMs: _totalMs,
                _errorCode,
                IdsRemoved: Text?.Guard.RemovedCount);
        }

        private int End(AnswerStatus status)
        {
            _status = status;
            _totalMs = Milliseconds(time.GetElapsedTime(started));
            return _totalMs.Value;
        }
    }
}
