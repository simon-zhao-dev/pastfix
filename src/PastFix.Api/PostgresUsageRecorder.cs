using Npgsql;
using PastFix.Assistant;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// Writes the answer usage rows to Postgres through <see cref="UsageStore"/>, which takes plain strings: this is where
/// the assistant's typed status and cost source become the column values.
/// </summary>
public sealed class PostgresUsageRecorder(NpgsqlDataSource dataSource) : IAnswerUsageRecorder
{
    public Task StartAsync(AnswerStarted start, CancellationToken cancellationToken) =>
        UsageStore.StartAsync(
            dataSource,
            new AnswerUsageStart(start.AnswerId, start.ClientId, start.CreatedAt.ToUniversalTime(), start.SearchMode,
                start.ChatModel, start.SourcesSent, start.ModelCalled),
            cancellationToken);

    public Task FinishAsync(Guid answerId, string clientId, AnswerFinished end, CancellationToken cancellationToken) =>
        UsageStore.FinishAsync(
            dataSource,
            answerId,
            clientId,
            new AnswerUsageEnd(
                end.CompletedAt.ToUniversalTime(), Lower(end.Status), end.Provider, end.GenerationId,
                end.Usage.InputTokens, end.Usage.OutputTokens, end.Usage.CostUsd,
                end.Usage.Source is { } source ? Lower(source) : null,
                end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped, end.FirstTokenMs, end.TotalMs,
                end.ErrorCode),
            cancellationToken);

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}
