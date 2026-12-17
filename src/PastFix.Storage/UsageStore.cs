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
/// <param name="IdsRemoved">Other clients' ticket IDs removed from the answer's prose (migration 006).</param>
public sealed record AnswerUsageEnd(
    DateTimeOffset CompletedAt, string Status, string? Provider, string? GenerationId, int? InputTokens, int? OutputTokens,
    decimal? CostUsd, string? CostSource, bool? Refused, bool? Truncated, int? CitationsValid, int? CitationsDropped,
    int? FirstTokenMs, int? TotalMs, string? ErrorCode, int? IdsRemoved = null);

/// <summary>
/// One row of usage_report: one UTC day, client and search mode. Times are in milliseconds, over completed answers.
/// <paramref name="IdsRemoved"/> sums other clients' ticket IDs removed from answer prose (migration 007).
/// </summary>
public sealed record UsageReportRow(
    DateOnly Day, string ClientId, string SearchMode, long Answers, long Answered, long Refused, long Failed, long Cancelled,
    long Abandoned, long Running, decimal CostUsd, long? InputTokens, long? OutputTokens, double? FirstTokenP50Ms,
    double? FirstTokenP95Ms, double? TotalP50Ms, double? TotalP95Ms, long IdsRemoved);

/// <summary>One UTC day's percentiles over every client's and mode's completed answers, in milliseconds.</summary>
public sealed record TimeReportRow(DateOnly Day, double? FirstTokenP50Ms, double? FirstTokenP95Ms, double? TotalP50Ms, double? TotalP95Ms);

/// <summary>What the admin page reads from the database for a period (counts and sizes only).</summary>
public sealed record AdminReport(
    IReadOnlyList<UsageReportRow> Usage, IReadOnlyList<TimeReportRow> Times, IReadOnlyList<QuotaDay> Quota,
    IReadOnlyList<RejectionDay> Rejections, long DatabaseBytes);

/// <summary>
/// One finished answer's row, as the API keeps it (in its state file) until it is flushed: what
/// <see cref="AnswerUsageStart"/> and <see cref="AnswerUsageEnd"/> hold, flat. Counts only, never text.
/// </summary>
public sealed record AnswerUsageRecord(
    Guid Id, string ClientId, DateTimeOffset CreatedAt, string SearchMode, string ChatModel, int SourcesSent, bool ModelCalled,
    DateTimeOffset CompletedAt, string Status, string? Provider, string? GenerationId, int? InputTokens, int? OutputTokens,
    decimal? CostUsd, string? CostSource, bool? Refused, bool? Truncated, int? CitationsValid, int? CitationsDropped,
    int? FirstTokenMs, int? TotalMs, string? ErrorCode, int? IdsRemoved = null)
{
    public static AnswerUsageRecord From(AnswerUsageStart start, AnswerUsageEnd end) => new(
        start.Id, start.ClientId, start.CreatedAt, start.SearchMode, start.ChatModel, start.SourcesSent, start.ModelCalled,
        end.CompletedAt, end.Status, end.Provider, end.GenerationId, end.InputTokens, end.OutputTokens, end.CostUsd,
        end.CostSource, end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped, end.FirstTokenMs, end.TotalMs,
        end.ErrorCode, end.IdsRemoved);
}

/// <summary>One UTC day's soft quota totals: CPU milliseconds and bytes sent.</summary>
public sealed record QuotaDay(DateOnly Day, long CpuMs, long BytesOut);

/// <summary>One UTC day's count of requests turned away for one reason.</summary>
public sealed record RejectionDay(DateOnly Day, string Reason, int Count);

/// <summary>What one flush sends: finished rows, and day totals. Every part is idempotent (see <see cref="UsageStore.FlushAsync"/>).</summary>
public sealed record UsageFlush(IReadOnlyList<AnswerUsageRecord> Rows, IReadOnlyList<QuotaDay> Quota, IReadOnlyList<RejectionDay> Rejections)
{
    public bool IsEmpty => Rows.Count == 0 && Quota.Count == 0 && Rejections.Count == 0;
}

/// <summary>What startup_state() reports: the newest load, the schema version, and today's (UTC) cost and quota totals.</summary>
public sealed record StartupState(Guid? LoadId, int? SchemaVersion, decimal CostUsd, long CpuMs, long BytesOut);

/// <summary>
/// Records one row per answer in answer_usage. The API keeps finished rows in its state file and writes them with
/// <see cref="FlushAsync"/> (M3); <see cref="StartAsync"/> and <see cref="FinishAsync"/> are M2's insert-then-finish,
/// whose 'started' rows a crash could leave behind (marked cancelled with error_code 'abandoned' by the startup sweep).
/// The table has no foreign key to clients on purpose: a data reload must not delete usage history. Under row-level
/// security (the app role), each write runs in a transaction set to its client, and only the security definer
/// functions see every client's rows.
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
                error_code = @ErrorCode, ids_removed = @IdsRemoved
            where id = @id and client_id = @clientId
            """,
            new
            {
                id, clientId, end.CompletedAt, end.Status, end.Provider, end.GenerationId, end.InputTokens, end.OutputTokens,
                end.CostUsd, end.CostSource, end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped,
                end.FirstTokenMs, end.TotalMs, end.ErrorCode, end.IdsRemoved,
            },
            transaction, cancellationToken: cancellationToken));
        if (updated == 0)
        {
            throw new InvalidOperationException($"No usage row {id} of client '{clientId}' to finish. Call StartAsync first.");
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Writes one flush in one transaction. Rows are upserted by id, each in a transaction set to its own client (so
    /// row-level security checks the client ID, as on insert); quota and rejection totals go through set_quota_usage and
    /// set_rejected_requests, which keep the greatest of the stored and the new day total. Sending the same flush twice
    /// leaves the database as after the first.
    /// </summary>
    public static async Task FlushAsync(NpgsqlDataSource dataSource, UsageFlush flush, CancellationToken cancellationToken = default)
    {
        var bad = flush.Rows.FirstOrDefault(r => !FinalStatuses.Contains(r.Status));
        if (bad is not null)
        {
            throw new ArgumentException($"Status must be one of {string.Join(", ", FinalStatuses)}, not '{bad.Status}'.", nameof(flush));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var client in flush.Rows.GroupBy(r => r.ClientId, StringComparer.Ordinal))
        {
            await Database.SetClientAsync(transaction, client.Key, cancellationToken);
            foreach (var row in client)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    insert into answer_usage (
                        id, client_id, created_at, completed_at, status, search_mode, chat_model, provider, generation_id,
                        sources_sent, model_called, input_tokens, output_tokens, cost_usd, cost_source, refused, truncated,
                        citations_valid, citations_dropped, first_token_ms, total_ms, error_code, ids_removed)
                    values (
                        @Id, @ClientId, @CreatedAt, @CompletedAt, @Status, @SearchMode, @ChatModel, @Provider, @GenerationId,
                        @SourcesSent, @ModelCalled, @InputTokens, @OutputTokens, @CostUsd, @CostSource, @Refused, @Truncated,
                        @CitationsValid, @CitationsDropped, @FirstTokenMs, @TotalMs, @ErrorCode, @IdsRemoved)
                    on conflict (id) do update set
                        completed_at = excluded.completed_at, status = excluded.status, provider = excluded.provider,
                        generation_id = excluded.generation_id, input_tokens = excluded.input_tokens,
                        output_tokens = excluded.output_tokens, cost_usd = excluded.cost_usd, cost_source = excluded.cost_source,
                        refused = excluded.refused, truncated = excluded.truncated, citations_valid = excluded.citations_valid,
                        citations_dropped = excluded.citations_dropped, first_token_ms = excluded.first_token_ms,
                        total_ms = excluded.total_ms, error_code = excluded.error_code, ids_removed = excluded.ids_removed
                    """,
                    row with { CreatedAt = row.CreatedAt.ToUniversalTime(), CompletedAt = row.CompletedAt.ToUniversalTime() },
                    transaction, cancellationToken: cancellationToken));
            }
        }

        // NpgsqlCommand rather than Dapper, so DateOnly goes over as a date.
        foreach (var quota in flush.Quota)
        {
            await using var command = new NpgsqlCommand("select set_quota_usage($1, $2, $3)", connection, transaction)
            {
                Parameters = { new() { Value = quota.Day }, new() { Value = quota.CpuMs }, new() { Value = quota.BytesOut } },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var rejection in flush.Rejections)
        {
            await using var command = new NpgsqlCommand("select set_rejected_requests($1, $2, $3)", connection, transaction)
            {
                Parameters = { new() { Value = rejection.Day }, new() { Value = rejection.Reason }, new() { Value = rejection.Count } },
            };
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>startup_state(today): read when the API has no usable state file, and on the first start after a load.</summary>
    public static async Task<StartupState> StartupStateAsync(NpgsqlDataSource dataSource, DateOnly today, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "select load_id, schema_version, cost_usd, cpu_ms, bytes_out from startup_state($1)", connection)
        {
            Parameters = { new() { Value = today } },
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new StartupState(
            reader.IsDBNull(0) ? null : reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.GetDecimal(2), reader.GetInt64(3), reader.GetInt64(4));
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
                Nullable<double>(reader, 16), reader.GetInt64(17)));
        }

        return rows;

        static T? Nullable<T>(NpgsqlDataReader reader, int ordinal) where T : struct =>
            reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<T>(ordinal);
    }

    /// <summary>
    /// Everything the admin page needs from the database for <paramref name="fromDay"/> to <paramref name="toDay"/>:
    /// usage_report, and the security definer functions time_report, quota_report, rejection_report and database_size
    /// (migration 005). Counts, sums and sizes only.
    /// </summary>
    public static async Task<AdminReport> AdminReportAsync(
        NpgsqlDataSource dataSource, DateOnly fromDay, DateOnly toDay, CancellationToken cancellationToken = default)
    {
        var usage = await UsageReportAsync(dataSource, fromDay, toDay, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);

        var times = new List<TimeReportRow>();
        await using (var reader = await RangeAsync(connection, "select * from time_report($1, $2)", fromDay, toDay, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                times.Add(new TimeReportRow(
                    reader.GetFieldValue<DateOnly>(0), Double(reader, 1), Double(reader, 2), Double(reader, 3), Double(reader, 4)));
            }
        }

        var quota = new List<QuotaDay>();
        await using (var reader = await RangeAsync(connection, "select * from quota_report($1, $2)", fromDay, toDay, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                quota.Add(new QuotaDay(reader.GetFieldValue<DateOnly>(0), reader.GetInt64(1), reader.GetInt64(2)));
            }
        }

        var rejections = new List<RejectionDay>();
        await using (var reader = await RangeAsync(connection, "select * from rejection_report($1, $2)", fromDay, toDay, cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rejections.Add(new RejectionDay(reader.GetFieldValue<DateOnly>(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        await using var size = new NpgsqlCommand("select database_size()", connection);
        var bytes = Convert.ToInt64(await size.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture);
        return new AdminReport(usage, times, quota, rejections, bytes);

        static double? Double(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

        static async Task<NpgsqlDataReader> RangeAsync(
            NpgsqlConnection connection, string sql, DateOnly from, DateOnly to, CancellationToken cancellationToken)
        {
            var command = new NpgsqlCommand(sql, connection)
            {
                Parameters = { new() { Value = from }, new() { Value = to } },
            };
            return await command.ExecuteReaderAsync(System.Data.CommandBehavior.Default, cancellationToken);
        }
    }
}
