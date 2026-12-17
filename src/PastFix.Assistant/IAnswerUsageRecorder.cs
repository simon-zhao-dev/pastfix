namespace PastFix.Assistant;

/// <summary>How an answer ended, for the usage row. A refusal is a completed answer with <c>refused</c> set.</summary>
public enum AnswerStatus
{
    Completed,
    Cancelled,
    Failed
}

/// <summary>What is known before the model is called.</summary>
/// <param name="ClientId">The guarded partition's canonical ID, never the request text.</param>
/// <param name="SearchMode">"keyword" or "hybrid".</param>
/// <param name="ModelCalled">False when nothing was retrieved, so no model call is made.</param>
public sealed record AnswerStarted(
    Guid AnswerId, string ClientId, DateTimeOffset CreatedAt, string SearchMode, string ChatModel, int SourcesSent, bool ModelCalled);

/// <summary>What is known when the answer ends. Counts only: the question and the answer text are never recorded.</summary>
/// <param name="ErrorCode">
/// One of <see cref="AnswerErrorCodes"/> for a failed answer, else null. (The startup sweep, not this recorder, writes
/// 'abandoned' on rows it cancels.)
/// </param>
public sealed record AnswerFinished(
    DateTimeOffset CompletedAt,
    AnswerStatus Status,
    ChatUsage Usage,
    string? Provider,
    string? GenerationId,
    bool? Refused,
    bool? Truncated,
    int? CitationsValid,
    int? CitationsDropped,
    int? FirstTokenMs,
    int? TotalMs,
    string? ErrorCode);

/// <summary>
/// Records one usage row per answer: started before the model is called, so a crash still leaves a record of the
/// spend, and finished when the answer ends however it ends. The API's implementation writes to Postgres.
/// </summary>
public interface IAnswerUsageRecorder
{
    Task StartAsync(AnswerStarted start, CancellationToken cancellationToken);

    /// <param name="clientId">The guarded ID the row was started with: the row is found only under its own client.</param>
    Task FinishAsync(Guid answerId, string clientId, AnswerFinished end, CancellationToken cancellationToken);
}
