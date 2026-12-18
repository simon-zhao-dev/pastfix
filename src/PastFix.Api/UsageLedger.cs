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
/// only if the database was touched in the last 4 minutes. Otherwise the row waits for a flush: once the oldest item not
/// in the database is 30 minutes old and the last flush was 30 minutes ago (<see cref="FlushDue"/>, checked every minute
/// and once just after a start, in the background, so at most 48 wakes a day). Quota totals alone wait 12 hours
/// (<see cref="QuotaOnlyFlushAfter"/>): App Service's health check pings every minute, so they change all day. The time of every attempt is saved, so
/// the 30 minutes hold across restarts even after a failed one. It also holds today's spend for the cap, the quota
/// totals (every day not flushed yet) and, through <see cref="RejectionCounter"/>, the rejection counts. If the state
/// file can't be written, answers pause (<see cref="StateUnwritable"/>) until a write works again.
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
    private DateTimeOffset? _countersDirtySince;
    private DateTimeOffset? _lastFlush;
    private volatile bool _stateUnwritable;

    /// <summary>The oldest unflushed item and the last flush must both be at least this old before a flush wakes the database.</summary>
    public static readonly TimeSpan FlushAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How old a change must be when the quota totals are all that is unflushed. App Service's health check pings
    /// <c>/api/health</c> every minute and keeps F1 loaded, and every response adds to the totals, so with the 30 minute
    /// rule an idle demo woke the database 48 times a day. The totals are safe in the state file and only feed the admin
    /// page's earlier days, so they go with the next row or rejection flush, or at most twice a day on their own.
    /// </summary>
    public static readonly TimeSpan QuotaOnlyFlushAfter = TimeSpan.FromHours(12);

    public LedgerMode Mode { get; private set; } = LedgerMode.Unseeded;

    /// <summary>
    /// The last write of the state file failed: answers pause (<c>state-unwritable</c>), since a finished answer could
    /// no longer be kept across a restart and the daily cap could be lost. Cleared by the next write that works.
    /// </summary>
    public bool StateUnwritable => _stateUnwritable;

    /// <summary>The last flush (or recovery check) that could wake the database, from this process or the state file.</summary>
    public DateTimeOffset? LastFlush
    {
        get
        {
            lock (_lock)
            {
                return _lastFlush;
            }
        }
    }

    /// <summary>
    /// Whether a flush may wake the database now: the last flush was at least 30 minutes ago, and a usage row or a
    /// rejection count is unflushed with the oldest of them (a row's completion, or the first counter change since the
    /// last flush) at least 30 minutes old; or only the quota totals are unflushed, changed at least 12 hours ago.
    /// </summary>
    public bool FlushDue
    {
        get
        {
            lock (_lock)
            {
                var now = time.GetUtcNow();
                NoteCounterChanges(now);
                if (!LastFlushLongAgo(now))
                {
                    return false;
                }

                DateTimeOffset? oldest = RejectionsDirty() ? _countersDirtySince : null;
                foreach (var row in _pending)
                {
                    if (oldest is null || row.CompletedAt < oldest)
                    {
                        oldest = row.CompletedAt;
                    }
                }

                if (oldest is { } o)
                {
                    return now - o >= FlushAfter;
                }

                // Only the quota totals (the health check's pings change them every minute).
                return QuotaDirty() && _countersDirtySince is { } since && now - since >= QuotaOnlyFlushAfter;
            }
        }
    }

    /// <summary>Whether the last flush or recovery check was at least 30 minutes ago (or never).</summary>
    public bool RecoveryDue
    {
        get
        {
            lock (_lock)
            {
                return LastFlushLongAgo(time.GetUtcNow());
            }
        }
    }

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
    /// for today, but its pending rows and its days' counters are kept until they are flushed. <paramref name="writable"/>
    /// is false in degraded mode.
    /// </summary>
    public void Restore(DemoState state, bool writable = true)
    {
        lock (_lock)
        {
            _day = state.Day;
            _cost = state.ModelCostUsd;
            var restoredRejections = false;
            foreach (var (day, quota, counts) in (state.EarlierDays ?? []).Append(new DayCounters(state.Day, state.Quota, state.Rejections)))
            {
                if (quota != QuotaTotals.Zero)
                {
                    _quota[day] = quota;
                    _quotaVersion++;
                }

                if (counts.Count > 0)
                {
                    rejections.Restore(day, counts);
                    restoredRejections = true;
                }
            }

            _pending.AddRange(state.Pending.Where(p => _pending.All(q => q.Id != p.Id)));
            _lastFlush = state.LastFlush;

            // The saving process knew whether its counters were all in the database; if not, they go with the next batch
            // (day totals, so sending them again is harmless).
            _countersDirtySince = state.UnflushedSince;
            _flushedQuota = state.UnflushedSince is null ? _quotaVersion : -1;
            // Rejections only if the file had some: otherwise unflushed quota totals alone would count as rejections and
            // wake the database 30 minutes after every start.
            _flushedRejections = state.UnflushedSince is null || !restoredRejections ? rejections.Version : -1;
            Roll();
            Mode = writable ? LedgerMode.Writable : LedgerMode.ReadOnly;
        }

        database.Restore(state.LastDatabaseTouch, state.CheckedLogin, state.NeonWakes);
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
            _countersDirtySince = null;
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
            _countersDirtySince ??= time.GetUtcNow();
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

        // A failure pauses answers; the spend is still counted in memory, and the next write that works gets the row out.
        await TrySaveAsync();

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
                NoteCounterChanges(time.GetUtcNow());
                counters = CountersVersion();
                var counts = rejections.Snapshot();
                var earlier = _quota.Keys.Concat(counts.Keys.Select(k => k.Day)).Where(d => d < _day).Distinct().Order()
                    .Select(d => new DayCounters(
                        d, _quota.GetValueOrDefault(d, QuotaTotals.Zero),
                        counts.Where(c => c.Key.Day == d).ToDictionary(c => c.Key.Reason, c => c.Value, StringComparer.Ordinal)))
                    .ToList();
                state = new DemoState(
                    DemoState.CurrentFormat, _day, _cost, _quota.GetValueOrDefault(_day, QuotaTotals.Zero),
                    rejections.For(_day), [.. _pending], database.LastTouch, database.CheckedLogin, _lastFlush,
                    CountersDirty() ? _countersDirtySince : null, earlier.Count == 0 ? null : earlier, database.WakesRecord);
            }

            await StateFile.WriteAsync(directory.Path, state);
            Interlocked.Exchange(ref _savedCounters, counters);
        }
        finally
        {
            _writer.Release();
        }
    }

    /// <summary>
    /// Writes the state file, and records whether that worked: a failure pauses answers (<see cref="StateUnwritable"/>),
    /// the next write that works resumes them. Returns whether it worked.
    /// </summary>
    public async Task<bool> TrySaveAsync()
    {
        try
        {
            await SaveAsync();
        }
        catch (Exception ex)
        {
            if (!_stateUnwritable)
            {
                logger.LogError(ex, "Could not write the state file in {Dir}: answers are paused (state-unwritable) until a write works.",
                    directory.Path);
            }

            _stateUnwritable = true;
            return false;
        }

        if (_stateUnwritable)
        {
            _stateUnwritable = false;
            logger.LogInformation("The state file can be written again; answers resume.");
        }

        return true;
    }

    /// <summary>
    /// The counters' part of the 60 second save: only when a rejection or a quota total changed since the last write, or
    /// the last write failed (so answers resume as soon as the state file can be written).
    /// </summary>
    public Task SaveCountersIfChangedAsync()
    {
        long counters;
        lock (_lock)
        {
            counters = CountersVersion();
        }

        return counters == Interlocked.Read(ref _savedCounters) && !_stateUnwritable ? Task.CompletedTask : (Task)TrySaveAsync();
    }

    /// <summary>
    /// The minute check: while answers are paused for the database, one recovery check every 30 minutes; otherwise a
    /// flush when <see cref="FlushDue"/>. Returns whether it reached for the database.
    /// </summary>
    public async Task<bool> FlushIfDueAsync(CancellationToken cancellationToken = default)
    {
        if (Mode == LedgerMode.ReadOnly)
        {
            return false;
        }

        if (database.Paused)
        {
            if (!RecoveryDue)
            {
                return false;
            }

            await TryRecoverAsync(cancellationToken);
            return true;
        }

        return Mode == LedgerMode.Writable && FlushDue && await FlushAsync(cancellationToken);
    }

    /// <summary>
    /// The check once a start serves (run by <see cref="UsageFlusher"/>, so no request waits for it): rows an
    /// earlier process left pending go out if startup woke the database anyway, or under the usual rule
    /// (<see cref="FlushDue"/>). F1 unloads after 20 idle minutes, so a short visit's usage goes out shortly after the
    /// next start. Returns whether it flushed.
    /// </summary>
    public async Task<bool> FlushAfterStartAsync(CancellationToken cancellationToken = default)
    {
        if (Mode != LedgerMode.Writable || database.Paused)
        {
            return false;
        }

        bool due;
        lock (_lock)
        {
            due = database.IsAwake && _pending.Count > 0;
        }

        return (due || FlushDue) && await FlushAsync(cancellationToken);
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
            DateTimeOffset startedAt;
            lock (_lock)
            {
                Roll();
                startedAt = time.GetUtcNow();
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

            lock (_lock)
            {
                // An attempt counts, whether or not it reaches the database: the next one waits 30 minutes.
                _lastFlush = startedAt;
            }

            var wakesBefore = database.Wakes;
            try
            {
                await database.RunAsync((source, ct) => UsageStore.FlushAsync(source, flush, ct), cancellationToken);
            }
            catch
            {
                // The attempt's time goes on disk too, so a restart before the next save still waits 30 minutes.
                await TrySaveAsync();
                throw;
            }

            var woke = database.Wakes > wakesBefore;

            var flushed = flush.Rows.Select(r => r.Id).ToHashSet();
            lock (_lock)
            {
                _pending.RemoveAll(r => flushed.Contains(r.Id));
                _flushedQuota = quotaVersion;
                _flushedRejections = rejectionVersion;
                // Anything changed during the flush is newer than its start.
                _countersDirtySince = CountersDirty() ? startedAt : null;
                foreach (var day in _quota.Keys.Where(d => d < today).ToList())
                {
                    _quota.Remove(day);
                }
            }

            rejections.ForgetBefore(today);
            await TrySaveAsync();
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

        lock (_lock)
        {
            _lastFlush = time.GetUtcNow();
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
            await TrySaveAsync();
            logger.LogInformation("The database is reachable again; answers resume.");
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
        {
            logger.LogWarning("The database is still unreachable ({Message}); answers stay paused.", ex.Message);

            // As after a failed flush: a restart still waits 30 minutes from this check.
            await TrySaveAsync();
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

    // Under _lock. A quota or rejection change not in the database yet.
    private bool CountersDirty() => QuotaDirty() || RejectionsDirty();

    // Under _lock.
    private bool QuotaDirty() => _quotaVersion != _flushedQuota;

    // Under _lock.
    private bool RejectionsDirty() => rejections.Version != _flushedRejections;

    // Under _lock. Rejections are counted elsewhere, so their first change since a flush is noticed here (within a minute).
    private void NoteCounterChanges(DateTimeOffset now)
    {
        if (_countersDirtySince is null && CountersDirty())
        {
            _countersDirtySince = now;
        }
    }

    // Under _lock.
    private bool LastFlushLongAgo(DateTimeOffset now) => _lastFlush is not { } last || now - last >= FlushAfter;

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
/// The ledger's timers: the counters are saved at most every 60 seconds when they changed (or the last write failed),
/// and every minute <see cref="UsageLedger.FlushIfDueAsync"/> flushes once the oldest unflushed item is 30 minutes old
/// and the last flush was 30 minutes ago (at most 48 wakes a day). The minute tick matters because F1 unloads the app
/// after 20 idle minutes, so a 30 minute timer would rarely fire. Once the app serves, the same check runs once
/// (<see cref="UsageLedger.FlushAfterStartAsync"/>), in the background, so a cold start never waits for Neon to wake.
/// While answers are paused because the database couldn't be reached, the check tries to reach it every 30 minutes
/// instead. At shutdown, if a shutdown hook runs, the state file is written once more; nothing depends on it.
/// </summary>
public sealed class UsageFlusher(UsageLedger ledger, TimeProvider time, IHostApplicationLifetime lifetime, ILogger<UsageFlusher> logger)
    : BackgroundService
{
    public static readonly TimeSpan SaveEvery = TimeSpan.FromSeconds(60);

    /// <summary>The shortest time between two flushes (<see cref="UsageLedger.FlushAfter"/>).</summary>
    public static readonly TimeSpan FlushEvery = UsageLedger.FlushAfter;

    /// <summary>How often the flush rule is checked.</summary>
    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    // A host can be stopped twice (by its owner, and by Run returning): both wait for the one shutdown write.
    private readonly Lock _stopping = new();
    private Task? _shutdownWrite;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            AfterStartAsync(stoppingToken),
            Every(SaveEvery, ledger.SaveCountersIfChangedAsync, "save the counters", stoppingToken),
            Every(CheckEvery, () => ledger.FlushIfDueAsync(stoppingToken), "flush the usage", stoppingToken));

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

    // Waits until the app serves, then runs the startup flush check once. A failure is logged and never stops the app
    // (except a privileged login, which stops it anyway); the attempt counts, so the minute check waits 30 minutes.
    private async Task AfterStartAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        using (stoppingToken.Register(() => started.TrySetCanceled(stoppingToken)))
        {
            try
            {
                await started.Task;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        try
        {
            await ledger.FlushAfterStartAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested && ex is not PrivilegedLoginException)
        {
            logger.LogWarning("Could not flush the pending usage after startup ({Message}); the minute check tries again in {Period}.",
                ex.Message, FlushEvery);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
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
