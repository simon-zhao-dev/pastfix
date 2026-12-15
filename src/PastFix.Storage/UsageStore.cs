using Dapper;
using Npgsql;

namespace PastFix.Storage;

/// <summary>What is known when an answer begins, before the model is called.</summary>
/// <param name="Id">The answerId sent to the browser.</param>
/// <param name="ClientId">From the guarded partition, never from the request text.</param>
/// <param name="SearchMode">"keyword" or "hybrid".</param>
/// <param name="ModelCalled">False for "no sources" refusals.</param>
public sealed record AnswerUsageStart(
    Guid Id, string ClientId, DateTimeOffset CreatedAt, string SearchMode, string ChatModel, int SourcesSent, bool ModelCalled);

/// <summary>What is known when an answer ends. Counts only: no question or answer text is ever stored.</summary>
/// <param name="Status">"completed", "cancelled" or "failed".</param>
/// <param name="CostSource">"openrouter" or "estimate", null when there is no cost.</param>
public sealed record AnswerUsageEnd(
    DateTimeOffset CompletedAt, string Status, string? Provider, string? GenerationId, int? InputTokens, int? OutputTokens,
    decimal? CostUsd, string? CostSource, bool? Refused, bool? Truncated, int? CitationsValid, int? CitationsDropped,
    int? FirstTokenMs, int? TotalMs, string? ErrorCode);

/// <summary>
/// Records one row per answer in answer_usage. The row is inserted before the model is called and finished
/// afterwards, so a crash leaves a 'started' row (later marked cancelled with error_code 'abandoned' by the startup
/// sweep) instead of losing the spend. The table has no foreign key to clients on purpose: a data reload must not
/// delete usage history.
/// </summary>
public static class UsageStore
{
    private static readonly string[] FinalStatuses = ["completed", "cancelled", "failed"];

    public static async Task StartAsync(NpgsqlDataSource dataSource, AnswerUsageStart start, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            insert into answer_usage (id, client_id, created_at, status, search_mode, chat_model, sources_sent, model_called)
            values (@Id, @ClientId, @CreatedAt, 'started', @SearchMode, @ChatModel, @SourcesSent, @ModelCalled)
            """,
            start, cancellationToken: cancellationToken));
    }

    public static async Task FinishAsync(NpgsqlDataSource dataSource, Guid id, AnswerUsageEnd end, CancellationToken cancellationToken = default)
    {
        if (!FinalStatuses.Contains(end.Status))
        {
            throw new ArgumentException($"Status must be one of {string.Join(", ", FinalStatuses)}, not '{end.Status}'.", nameof(end));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition(
            """
            update answer_usage set
                completed_at = @CompletedAt, status = @Status, provider = @Provider, generation_id = @GenerationId,
                input_tokens = @InputTokens, output_tokens = @OutputTokens, cost_usd = @CostUsd, cost_source = @CostSource,
                refused = @Refused, truncated = @Truncated, citations_valid = @CitationsValid,
                citations_dropped = @CitationsDropped, first_token_ms = @FirstTokenMs, total_ms = @TotalMs,
                error_code = @ErrorCode
            where id = @id
            """,
            new
            {
                id, end.CompletedAt, end.Status, end.Provider, end.GenerationId, end.InputTokens, end.OutputTokens,
                end.CostUsd, end.CostSource, end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped,
                end.FirstTokenMs, end.TotalMs, end.ErrorCode,
            },
            cancellationToken: cancellationToken));
        if (updated == 0)
        {
            throw new InvalidOperationException($"No usage row {id} to finish. Call StartAsync first.");
        }
    }

    /// <summary>
    /// Marks rows still 'started' that began before <paramref name="olderThan"/> as 'cancelled' with error_code
    /// 'abandoned' (so a crash differs from a user cancel), finished at <paramref name="now"/>: the process that wrote
    /// them died before it could finish them. Counts only; nothing else is touched. Returns how many rows were changed (zero is normal).
    /// </summary>
    public static async Task<int> CancelAbandonedAsync(
        NpgsqlDataSource dataSource, DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition(
            "update answer_usage set status = 'cancelled', completed_at = @now, error_code = 'abandoned' where status = 'started' and created_at < @olderThan",
            new { olderThan = olderThan.ToUniversalTime(), now = now.ToUniversalTime() }, cancellationToken: cancellationToken));
    }

    /// <summary>Total of the known costs for rows created in [from, to), for one client or, with null, all clients.</summary>
    public static async Task<decimal> SumCostAsync(
        NpgsqlDataSource dataSource, string? clientId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            """
            select coalesce(sum(cost_usd), 0) from answer_usage
            where created_at >= @from and created_at < @to and (@clientId::text is null or client_id = @clientId)
            """,
            new { clientId, from, to }, cancellationToken: cancellationToken));
    }
}
