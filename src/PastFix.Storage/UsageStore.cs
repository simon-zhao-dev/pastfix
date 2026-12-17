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

/// <summary>One row of usage_report: one UTC day, client and search mode. Times are in milliseconds, over completed answers.</summary>
public sealed record UsageReportRow(
    DateOnly Day, string ClientId, string SearchMode, long Answers, long Answered, long Refused, long Failed, long Cancelled,
    long Abandoned, long Running, decimal CostUsd, long? InputTokens, long? OutputTokens, double? FirstTokenP50Ms,
    double? FirstTokenP95Ms, double? TotalP50Ms, double? TotalP95Ms);

/// <summary>
/// Records one row per answer in answer_usage. The row is inserted before the model is called and finished
/// afterwards, so a crash leaves a 'started' row (later marked cancelled with error_code 'abandoned' by the startup
/// sweep) instead of losing the spend. The table has no foreign key to clients on purpose: a data reload must not
/// delete usage history. Under row-level security (the app role), each write runs in a transaction set to its client,
/// and only the security definer functions see every client's rows.
/// </summary>
public static class UsageStore
{
    private static readonly string[] FinalStatuses = ["completed", "cancelled", "failed"];

    /// <summary>Inserts the 'started' row, in a transaction set to its own client (row-level security checks it).</summary>
    public static async Task StartAsync(NpgsqlDataSource dataSource, AnswerUsageStart start, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await Database.BeginClientTransactionAsync(connection, start.ClientId, cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            insert into answer_usage (id, client_id, created_at, status, search_mode, chat_model, sources_sent, model_called)
            values (@Id, @ClientId, @CreatedAt, 'started', @SearchMode, @ChatModel, @SourcesSent, @ModelCalled)
            """,
            start, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Finishes the row <paramref name="id"/> of <paramref name="clientId"/> (the guarded ID the row was started
    /// with). A row of another client is not found, both by the filter and by row-level security.
    /// </summary>
    public static async Task FinishAsync(
        NpgsqlDataSource dataSource, Guid id, string clientId, AnswerUsageEnd end, CancellationToken cancellationToken = default)
    {
        if (!FinalStatuses.Contains(end.Status))
        {
            throw new ArgumentException($"Status must be one of {string.Join(", ", FinalStatuses)}, not '{end.Status}'.", nameof(end));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await Database.BeginClientTransactionAsync(connection, clientId, cancellationToken);
        var updated = await connection.ExecuteAsync(new CommandDefinition(
            """
            update answer_usage set
                completed_at = @CompletedAt, status = @Status, provider = @Provider, generation_id = @GenerationId,
                input_tokens = @InputTokens, output_tokens = @OutputTokens, cost_usd = @CostUsd, cost_source = @CostSource,
                refused = @Refused, truncated = @Truncated, citations_valid = @CitationsValid,
                citations_dropped = @CitationsDropped, first_token_ms = @FirstTokenMs, total_ms = @TotalMs,
                error_code = @ErrorCode
            where id = @id and client_id = @clientId
            """,
            new
            {
                id, clientId, end.CompletedAt, end.Status, end.Provider, end.GenerationId, end.InputTokens, end.OutputTokens,
                end.CostUsd, end.CostSource, end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped,
                end.FirstTokenMs, end.TotalMs, end.ErrorCode,
            },
            transaction, cancellationToken: cancellationToken));
        if (updated == 0)
        {
            throw new InvalidOperationException($"No usage row {id} of client '{clientId}' to finish. Call StartAsync first.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Marks rows still 'started' that began before <paramref name="olderThan"/> as 'cancelled' with error_code
    /// 'abandoned' (so a crash differs from a user cancel), finished at <paramref name="now"/>: the process that wrote
    /// them died before it could finish them. Counts only; nothing else is touched. Every client's rows, through the
    /// security definer function cancel_abandoned_answers. Returns how many rows were changed (zero is normal).
    /// </summary>
    public static async Task<int> CancelAbandonedAsync(
        NpgsqlDataSource dataSource, DateTimeOffset olderThan, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "select cancel_abandoned_answers(@olderThan, @now)",
            new { olderThan = olderThan.ToUniversalTime(), now = now.ToUniversalTime() }, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// The known cost of every client's rows created since <paramref name="since"/>, plus
    /// <paramref name="reservePerRunning"/> for each of those rows still 'started' (the daily cap's figure), through the
    /// security definer function usage_cost_since.
    /// </summary>
    public static async Task<decimal> SumCostAsync(
        NpgsqlDataSource dataSource, DateTimeOffset since, decimal reservePerRunning, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<decimal>(new CommandDefinition(
            "select usage_cost_since(@since, @reservePerRunning)",
            new { since = since.ToUniversalTime(), reservePerRunning }, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Counts and sums per UTC day (<paramref name="fromDay"/> to <paramref name="toDay"/>, both included), client and
    /// search mode, through the security definer function usage_report. No text, only numbers.
    /// </summary>
    public static async Task<IReadOnlyList<UsageReportRow>> UsageReportAsync(
        NpgsqlDataSource dataSource, DateOnly fromDay, DateOnly toDay, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("select * from usage_report($1, $2)", connection)
        {
            Parameters = { new() { Value = fromDay }, new() { Value = toDay } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<UsageReportRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new UsageReportRow(
                reader.GetFieldValue<DateOnly>(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8),
                reader.GetInt64(9), reader.GetDecimal(10), Nullable<long>(reader, 11), Nullable<long>(reader, 12),
                Nullable<double>(reader, 13), Nullable<double>(reader, 14), Nullable<double>(reader, 15),
                Nullable<double>(reader, 16)));
        }

        return rows;

        static T? Nullable<T>(NpgsqlDataReader reader, int ordinal) where T : struct =>
            reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);
    }
}
