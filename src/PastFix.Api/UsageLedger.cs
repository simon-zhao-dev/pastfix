using Npgsql;
using PastFix.Assistant;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>Whether the ledger may write the state file.</summary>
public enum LedgerMode
{
    /// <summary>Today's spend isn't known yet (no state file, and the database couldn't be reached): nothing is written.</summary>
    Unseeded,

    /// <summary>Restored from the state file or seeded from the database: the normal case.</summary>
    Writable,

    /// <summary>Degraded mode (the schema is behind): the state file is read, never written, and nothing is flushed.</summary>
    ReadOnly
}

/// <summary>
/// The answers' usage, kept so the database can sleep (plan 3.5 and 4.6). It is the <see cref="IAnswerUsageRecorder"/>:
/// an answer's start is held in memory (the daily cap has already reserved its worst-case cost); when it finishes, its
/// row and cost go into the state file before the answer's <c>done</c> event is sent, and to the database straight away
/// only if the database was touched in the last 4 minutes. Otherwise the row waits for the next flush, at most every 30
/// minutes and only when something is pending (<see cref="UsageFlusher"/>). It also holds today's spend for the cap,
/// the quota totals and, through <see cref="RejectionCounter"/>, the rejection counts.
/// </summary>
public sealed partial class UsageLedger(
    StateDirectory directory, DatabaseActivity database, RejectionCounter rejections, TimeProvider time, ILogger<UsageLedger> logger)
    : IAnswerUsageRecorder
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _flusher = new(1, 1);
    private readonly Dictionary<Guid, AnswerStarted> _running = [];
    private readonly List<AnswerUsageRecord> _pending = [];
    private readonly Dictionary<DateOnly, QuotaTotals> _quota = [];
    private DateOnly _day = Today(time);
    private decimal _cost;
    private int _reservations;
    private long _quotaVersion;
    private long _savedCounters = -1;
    private long _flushedQuota;
    private long _flushedRejections;

    public LedgerMode Mode { get; private set; } = LedgerMode.Unseeded;

    /// <summary>The cost of today's (UTC) finished answers.</summary>
    public decimal SpentToday
    {
        get
        {
            lock (_lock)
            {
                Roll();
                return _cost;
            }
        }
    }

    /// <summary>Cap reservations held by answers still running.</summary>
    public int Reservations
    {
        get
        {
            lock (_lock)
            {
                return _reservations;
            }
        }
    }

    /// <summary>Rows not yet in the database, oldest first.</summary>
    public IReadOnlyList<AnswerUsageRecord> Pending
    {
        get
        {
            lock (_lock)
            {
                return [.. _pending];
            }
        }
    }

    /// <summary>Today's soft quota totals.</summary>
    public QuotaTotals Quota
    {
        get
        {
            lock (_lock)
            {
                Roll();
                return _quota.GetValueOrDefault(_day, QuotaTotals.Zero);
            }
        }
    }

    /// <summary>
    /// Takes up what an earlier process saved. A state file from an earlier UTC day gives no spend, quota or rejections
    /// for today, but its pending rows are kept until they are flushed. <paramref name="writable"/> is false in degraded mode.
    /// </summary>
    public void Restore(DemoState state, bool writable = true)
    {
        lock (_lock)
        {
            _day = state.Day;
            _cost = state.ModelCostUsd;
            if (state.Quota != QuotaTotals.Zero)
            {
                _quota[state.Day] = state.Quota;
                _quotaVersion++;
            }

            if (state.Rejections.Count > 0)
            {
                rejections.Restore(state.Day, state.Rejections);
            }

            _pending.AddRange(state.Pending.Where(p => _pending.All(q => q.Id != p.Id)));
            Roll();
            Mode = writable ? LedgerMode.Writable : LedgerMode.ReadOnly;
        }

        // Not known to be in the database: flushed with the next batch (day totals, so that is harmless).
        _flushedRejections = state.Rejections.Count > 0 ? -1 : rejections.Version;
        database.Restore(state.LastDatabaseTouch, state.CheckedLogin);
    }

    /// <summary>Today's spend and quota totals from the database, when there is no usable state file.</summary>
    public void Seed(StartupState state)
    {
        lock (_lock)
        {
            _day = Today(time);
            _cost = state.CostUsd;
            if (state.CpuMs != 0 || state.BytesOut != 0)
            {
                _quota[_day] = new QuotaTotals(state.CpuMs, state.BytesOut);
            }

            _flushedQuota = _quotaVersion;
            Mode = LedgerMode.Writable;
        }
    }

    /// <summary>Degraded mode without a state file: nothing to restore, and nothing is written.</summary>
    public void ReadOnly() => Mode = LedgerMode.ReadOnly;

    /// <summary>Today's quota totals, from the soft quota guard (task 6). Saved at most every 60 seconds.</summary>
    public void RecordQuota(QuotaTotals today)
    {
        lock (_lock)
        {
            Roll();
            _quota[_day] = today;
            _quotaVersion++;
        }
    }

    /// <summary>
    /// Reserves <paramref name="reserve"/> for one more answer, unless today's spend plus every running answer's reserve
    /// plus this one would pass <paramref name="limit"/>. Null when it would.
    /// </summary>
    public CapReservation? TryReserve(decimal limit, decimal reserve)
    {
        lock (_lock)
        {
            Roll();
            if (_cost + (_reservations + 1) * reserve > limit)
            {
                return null;
            }

            _reservations++;
        }

        return new CapReservation(() =>
        {
            lock (_lock)
            {
                _reservations--;
            }
        });
    }

    /// <summary>Holds the start in memory; nothing is written until the answer finishes.</summary>
    public Task StartAsync(AnswerStarted start, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _running[start.AnswerId] = start;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Adds the row and its cost, writes the state file, then writes through to the database if it is awake. Returns
    /// once the state file holds the row, so the caller can send <c>done</c>.
    /// </summary>
    public async Task FinishAsync(Guid answerId, string clientId, AnswerFinished end, CancellationToken cancellationToken)
    {
        AnswerUsageRecord row;
        lock (_lock)
        {
            if (!_running.Remove(answerId, out var start))
            {
                throw new InvalidOperationException($"No usage row {answerId} to finish. Call StartAsync first.");
            }

            if (!string.Equals(start.ClientId, clientId, StringComparison.Ordinal))
            {
                _running[answerId] = start;
                throw new InvalidOperationException($"Usage row {answerId} belongs to another client.");
            }

            row = ToRecord(start, end);
            Roll();
            _cost += end.Usage.CostUsd ?? 0m;
            _pending.Add(row);
        }

        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            // The spend is still counted in memory; the next write (or the flush) gets the row out.
            logger.LogError(ex, "Could not write the state file after answer {AnswerId}.", answerId);
        }

        if (database.IsAwake)
        {
            await TryFlushAsync("write-through");
        }
    }

    /// <summary>Writes the state file (counts only). Does nothing unless the ledger is <see cref="LedgerMode.Writable"/>.</summary>
    public async Task SaveAsync()
    {
        if (Mode != LedgerMode.Writable)
        {
            return;
        }

        await _writer.WaitAsync();
        try
        {
            // Captured inside the writer, so a later write never carries older content than an earlier one.
            DemoState state;
            long counters;
            lock (_lock)
            {
                Roll();
                counters = CountersVersion();
                state = new DemoState(
                    DemoState.CurrentFormat, _day, _cost, _quota.GetValueOrDefault(_day, QuotaTotals.Zero),
                    rejections.For(_day), [.. _pending], database.LastTouch, database.CheckedLogin);
            }

            await StateFile.WriteAsync(directory.Path, state);
            Interlocked.Exchange(ref _savedCounters, counters);
        }
        finally
        {
            _writer.Release();
        }
    }

    /// <summary>The counters' part of the 60 second save: only when a rejection or a quota total changed since the last write.</summary>
    public Task SaveCountersIfChangedAsync()
    {
        long counters;
        lock (_lock)
        {
            counters = CountersVersion();
        }

        return counters == Interlocked.Read(ref _savedCounters) ? Task.CompletedTask : SaveAsync();
    }

    /// <summary>
    /// Sends the pending rows and the changed day totals in one transaction, then removes the rows from the state file.
    /// Every part is idempotent (rows upserted by id, totals as the greatest of stored and new), so a crash between the
    /// commit and the file's rewrite can't double-count. Returns false when there was nothing to send. Throws when the
    /// database can't be reached; the rows stay pending.
    /// </summary>
    public async Task<bool> FlushAsync(CancellationToken cancellationToken = default)
    {
        if (Mode != LedgerMode.Writable)
        {
            return false;
        }

        await _flusher.WaitAsync(cancellationToken);
        try
        {
            UsageFlush flush;
            long quotaVersion, rejectionVersion;
            DateOnly today;
            lock (_lock)
            {
                Roll();
                today = _day;
                quotaVersion = _quotaVersion;
                rejectionVersion = rejections.Version;
                var quota = quotaVersion == _flushedQuota
                    ? []
                    : _quota.Select(q => new QuotaDay(q.Key, q.Value.CpuMs, q.Value.BytesOut)).ToList();
                var rejected = rejectionVersion == _flushedRejections
                    ? []
                    : rejections.Snapshot().Select(r => new RejectionDay(r.Key.Day, r.Key.Reason, r.Value)).ToList();
                flush = new UsageFlush([.. _pending], quota, rejected);
            }

            if (flush.IsEmpty)
            {
                return false;
            }

            var wakesBefore = database.Wakes;
            await database.RunAsync((source, ct) => UsageStore.FlushAsync(source, flush, ct), cancellationToken);
            var woke = database.Wakes > wakesBefore;

            var flushed = flush.Rows.Select(r => r.Id).ToHashSet();
            lock (_lock)
            {
                _pending.RemoveAll(r => flushed.Contains(r.Id));
                _flushedQuota = quotaVersion;
                _flushedRejections = rejectionVersion;
                foreach (var day in _quota.Keys.Where(d => d < today).ToList())
                {
                    _quota.Remove(day);
                }
            }

            rejections.ForgetBefore(today);
            await SaveAsync();
            LogFlushed(logger, flush.Rows.Count, flush.Quota.Count, flush.Rejections.Count, woke);
            return true;
        }
        finally
        {
            _flusher.Release();
        }
    }

    /// <summary>
    /// After startup couldn't reach the database (<see cref="DatabaseActivity.Paused"/>): seed today's spend if it isn't
    /// known yet, else one select 1; when that works, answers resume.
    /// </summary>
    public async Task TryRecoverAsync(CancellationToken cancellationToken = default)
    {
        if (!database.Paused || Mode == LedgerMode.ReadOnly)
        {
            return;
        }

        try
        {
            if (Mode == LedgerMode.Unseeded)
            {
                var today = Today(time);
                Seed(await database.RunAsync((source, ct) => UsageStore.StartupStateAsync(source, today, ct), cancellationToken));
            }
            else
            {
                await database.TouchAsync(cancellationToken);
            }

            database.Resume();
            await SaveAsync();
            logger.LogInformation("The database is reachable again; answers resume.");
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            logger.LogWarning("The database is still unreachable ({Message}); answers stay paused.", ex.Message);
        }
    }

    [LoggerMessage(EventId = 1, EventName = "UsageFlushed", Level = LogLevel.Information,
        Message = "Flushed {Rows} usage rows, {QuotaDays} quota days and {RejectionCounts} rejection counts; database woken: {Woke}")]
    private static partial void LogFlushed(ILogger logger, int rows, int quotaDays, int rejectionCounts, bool woke);

    private async Task TryFlushAsync(string why)
    {
        try
        {
            await FlushAsync();
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            logger.LogWarning("The {Why} flush failed ({Message}); the rows stay in the state file for the next one.", why, ex.Message);
        }
    }

    private long CountersVersion() => _quotaVersion + rejections.Version;

    // A new UTC day: the spend starts again. Pending rows, and earlier days' quota totals not yet flushed, are kept.
    private void Roll()
    {
        var today = Today(time);
        if (today > _day)
        {
            _day = today;
            _cost = 0m;
        }
    }

    private static DateOnly Today(TimeProvider time) => DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

    private static AnswerUsageRecord ToRecord(AnswerStarted start, AnswerFinished end) => AnswerUsageRecord.From(
        new AnswerUsageStart(start.AnswerId, start.ClientId, start.CreatedAt.ToUniversalTime(), start.SearchMode,
            start.ChatModel, start.SourcesSent, start.ModelCalled),
        new AnswerUsageEnd(
            end.CompletedAt.ToUniversalTime(), Lower(end.Status), end.Provider, end.GenerationId,
            end.Usage.InputTokens, end.Usage.OutputTokens, end.Usage.CostUsd,
            end.Usage.Source is { } source ? Lower(source) : null,
            end.Refused, end.Truncated, end.CitationsValid, end.CitationsDropped, end.FirstTokenMs, end.TotalMs,
            end.ErrorCode, end.IdsRemoved));

    private static string Lower<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}

/// <summary>One answer's reservation under the daily cap; releasing twice is harmless.</summary>
public sealed class CapReservation(Action release)
{
    private Action? _release = release;

    public void Release() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>
/// The ledger's timers: the counters are saved at most every 60 seconds when they changed, and pending usage is flushed
/// at most every 30 minutes, only when something is pending (at most 48 wakes a day). While answers are paused because
/// the database couldn't be reached, the 30 minute tick tries to reach it instead. At shutdown, if a shutdown hook
/// runs, the state file is written once more; nothing depends on it.
/// </summary>
public sealed class UsageFlusher(UsageLedger ledger, DatabaseActivity database, TimeProvider time, ILogger<UsageFlusher> logger)
    : BackgroundService
{
    public static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan FlushEvery = TimeSpan.FromMinutes(30);

    // A host can be stopped twice (by its owner, and by Run returning): both wait for the one shutdown write.
    private readonly Lock _stopping = new();
    private Task? _shutdownWrite;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            Every(SaveEvery, ledger.SaveCountersIfChangedAsync, "save the counters", stoppingToken),
            Every(FlushEvery, async () =>
            {
                if (database.Paused)
                {
                    await ledger.TryRecoverAsync(stoppingToken);
                }
                else
                {
                    await ledger.FlushAsync(stoppingToken);
                }
            }, "flush the usage", stoppingToken));

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task write;
        lock (_stopping)
        {
            write = _shutdownWrite ??= SaveAtShutdownAsync();
        }

        await write;
    }

    private async Task SaveAtShutdownAsync()
    {
        try
        {
            await ledger.SaveAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write the state file at shutdown; the last write stands.");
        }
    }

    private async Task Every(TimeSpan period, Func<Task> work, string what, CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(period, time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await work();
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is not PrivilegedLoginException)
                {
                    logger.LogWarning(ex, "Could not {What}; trying again in {Period}.", what, period);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
