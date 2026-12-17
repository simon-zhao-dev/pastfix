namespace PastFix.Api;

/// <summary>The limits from <c>Limits:*</c>. In memory, so they reset when the app restarts (F1 runs exactly one instance).</summary>
public sealed class LimitSettings
{
    public const string SectionName = "Limits";

    public int AnswersPerHour { get; init; } = 10;
    public int ConcurrentAnswers { get; init; } = 4;
    public int HybridPerHour { get; init; } = 60;
    public int RequestsPerMinute { get; init; } = 60;
    public int RequestsPerHour { get; init; } = 600;

    /// <summary>App Service F1's daily CPU quota in seconds (60 minutes); the soft quota guard acts at 80%.</summary>
    public int CpuSecondsPerDay { get; init; } = 3600;

    /// <summary>App Service F1's daily outbound data quota in bytes (165 MB); the soft quota guard acts at 80%.</summary>
    public long BytesOutPerDay { get; init; } = 165_000_000;

    /// <summary>The <c>Limits:*</c> settings; every one must be positive, or startup stops.</summary>
    public static LimitSettings From(IConfiguration config)
    {
        var settings = config.GetSection(SectionName).Get<LimitSettings>() ?? new LimitSettings();
        var invalid = new (string Name, long Value)[]
            {
                (nameof(AnswersPerHour), settings.AnswersPerHour), (nameof(ConcurrentAnswers), settings.ConcurrentAnswers),
                (nameof(HybridPerHour), settings.HybridPerHour), (nameof(RequestsPerMinute), settings.RequestsPerMinute),
                (nameof(RequestsPerHour), settings.RequestsPerHour), (nameof(CpuSecondsPerDay), settings.CpuSecondsPerDay),
                (nameof(BytesOutPerDay), settings.BytesOutPerDay),
            }
            .Where(s => s.Value <= 0)
            .Select(s => $"{SectionName}:{s.Name} is {s.Value}")
            .ToList();
        return invalid.Count == 0
            ? settings
            : throw new InvalidOperationException(
                $"{string.Join(", ", invalid)}. Every limit must be a positive number; leave a setting out for its default.");
    }
}

/// <summary>Why a request was turned away. The values are the problem type suffixes.</summary>
public static class RejectionReasons
{
    public const string AnswerLimit = "answer-limit";
    public const string Busy = "busy";
    public const string HybridLimit = "hybrid-limit";
    public const string RequestLimit = "request-limit";
    public const string DailyCap = "daily-cap";
    public const string DailyQuota = "daily-quota";
    public const string Challenge = "challenge";
    public const string ChallengeUnavailable = "challenge-unavailable";

    public static string TypeUri(string reason) => $"urn:pastfix:problem:{reason}";
}

/// <summary>
/// How many requests were turned away, per reason and UTC day. Counts only: nothing about who. Today's counts are
/// kept in the state file by the <see cref="UsageLedger"/> (so they survive a restart) and flushed with the usage rows
/// to rejected_requests as day totals.
/// </summary>
public sealed partial class RejectionCounter(TimeProvider time, ILogger<RejectionCounter>? logger = null)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(DateOnly Day, string Reason), int> _counts = [];
    private long _version;
    private readonly Dictionary<string, (DateTimeOffset Last, int Skipped)> _logged = [];

    /// <summary>The shortest time between two log lines for one reason.</summary>
    public static readonly TimeSpan LogEvery = TimeSpan.FromMinutes(1);

    /// <summary>Goes up with every change, so the ledger knows when there is something to save or flush.</summary>
    public long Version => Interlocked.Read(ref _version);

    public void Count(string reason)
    {
        var now = time.GetUtcNow();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        int? suppressed = null;
        lock (_lock)
        {
            _counts[(day, reason)] = _counts.GetValueOrDefault((day, reason)) + 1;
            Interlocked.Increment(ref _version);

            // At most one line per reason per minute, so a flood can't fill the log; the counts above stay exact.
            var (last, skipped) = _logged.GetValueOrDefault(reason);
            if (logger is not null && (last == default || now - last >= LogEvery))
            {
                _logged[reason] = (now, 0);
                suppressed = skipped;
            }
            else
            {
                _logged[reason] = (last, skipped + 1);
            }
        }

        // The reason and a count only: nothing about the request or who sent it.
        if (suppressed is { } more)
        {
            LogTurnedAway(logger!, reason, more);
        }
    }

    [LoggerMessage(EventId = 1, EventName = "RequestTurnedAway", Level = LogLevel.Warning,
        Message = "Turned away a request: {Reason} ({Suppressed} more since the last line)")]
    private static partial void LogTurnedAway(ILogger logger, string reason, int suppressed);

    /// <summary>Every count so far, by day and reason.</summary>
    public IReadOnlyDictionary<(DateOnly Day, string Reason), int> Snapshot()
    {
        lock (_lock)
        {
            return new Dictionary<(DateOnly, string), int>(_counts);
        }
    }

    /// <summary>One day's counts, by reason.</summary>
    public IReadOnlyDictionary<string, int> For(DateOnly day)
    {
        lock (_lock)
        {
            return _counts.Where(c => c.Key.Day == day).ToDictionary(c => c.Key.Reason, c => c.Value, StringComparer.Ordinal);
        }
    }

    /// <summary>Counts an earlier process saved for <paramref name="day"/>; added to anything counted since.</summary>
    public void Restore(DateOnly day, IReadOnlyDictionary<string, int> counts)
    {
        lock (_lock)
        {
            foreach (var (reason, count) in counts)
            {
                _counts[(day, reason)] = _counts.GetValueOrDefault((day, reason)) + count;
            }
        }
    }

    /// <summary>Drops the days before <paramref name="today"/> once they are in the database: their totals can't change.</summary>
    public void ForgetBefore(DateOnly today)
    {
        lock (_lock)
        {
            foreach (var key in _counts.Keys.Where(k => k.Day < today).ToList())
            {
                _counts.Remove(key);
            }
        }
    }

    public int Today(string reason) => Snapshot().GetValueOrDefault((DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime), reason));
}

/// <summary>
/// Sliding-window counters per visitor key. A hit is recorded only when every window has room, so a turned-away
/// request does not extend anyone's wait.
/// </summary>
public sealed class VisitorWindows(TimeProvider time, params (int Limit, TimeSpan Window)[] rules)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<long>> _hits = [];
    private readonly TimeSpan _longest = rules.Max(r => r.Window);
    private long _lastSweep;

    /// <summary>Records a hit, or says how long until there would be room. <paramref name="stamp"/> identifies the hit for <see cref="Refund"/>.</summary>
    public bool TryHit(string key, out TimeSpan retryAfter, out long stamp)
    {
        stamp = 0;
        var now = time.GetTimestamp();
        lock (_lock)
        {
            Sweep(now);
            var queue = _hits.TryGetValue(key, out var existing) ? existing : _hits[key] = new Queue<long>();
            Prune(queue, now);

            retryAfter = TimeSpan.Zero;
            foreach (var (limit, window) in rules)
            {
                var inWindow = queue.Where(t => time.GetElapsedTime(t, now) < window).ToList();
                if (inWindow.Count >= limit)
                {
                    // Room appears when the hit that is limit-th from the newest leaves the window.
                    var wait = window - time.GetElapsedTime(inWindow[inWindow.Count - limit], now);
                    retryAfter = wait > retryAfter ? wait : retryAfter;
                }
            }

            if (retryAfter > TimeSpan.Zero)
            {
                return false;
            }

            queue.Enqueue(now);
            stamp = now;
            return true;
        }
    }

    /// <summary>Takes back one recorded hit (the visitor was turned away for another reason, or the answer never started).</summary>
    public void Refund(string key, long stamp)
    {
        lock (_lock)
        {
            if (_hits.TryGetValue(key, out var queue) && queue.Contains(stamp))
            {
                var kept = queue.ToList();
                kept.Remove(stamp);
                _hits[key] = new Queue<long>(kept);
            }
        }
    }

    private void Prune(Queue<long> queue, long now)
    {
        while (queue.Count > 0 && time.GetElapsedTime(queue.Peek(), now) >= _longest)
        {
            queue.Dequeue();
        }
    }

    // Visitors who left are forgotten at most once a minute, so the table can't grow without bound.
    private void Sweep(long now)
    {
        if (_lastSweep != 0 && time.GetElapsedTime(_lastSweep, now) < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastSweep = now;
        foreach (var (key, queue) in _hits.ToList())
        {
            Prune(queue, now);
            if (queue.Count == 0)
            {
                _hits.Remove(key);
            }
        }
    }
}

/// <summary>
/// The four limits of the public demo, plus the problem responses for them. They run inside the handlers, not in the
/// built-in rate limiter middleware, so they come after validation and the client guard and bad requests don't count.
/// </summary>
public sealed class RateLimits
{
    private readonly VisitorWindows _answers;
    private readonly VisitorWindows _hybrid;
    private readonly VisitorWindows _requests;
    private readonly int _maxConcurrent;
    private int _running;

    public RateLimits(LimitSettings settings, TimeProvider time, VisitorKey visitors, RejectionCounter rejections)
    {
        Visitors = visitors;
        Rejections = rejections;
        _maxConcurrent = settings.ConcurrentAnswers;
        _answers = new VisitorWindows(time, (settings.AnswersPerHour, TimeSpan.FromHours(1)));
        _hybrid = new VisitorWindows(time, (settings.HybridPerHour, TimeSpan.FromHours(1)));
        _requests = new VisitorWindows(time,
            (settings.RequestsPerMinute, TimeSpan.FromMinutes(1)), (settings.RequestsPerHour, TimeSpan.FromHours(1)));
    }

    public VisitorKey Visitors { get; }

    public RejectionCounter Rejections { get; }

    /// <summary>
    /// Uses one of this request's visitor's hourly answers: null when it was used (then <paramref name="allowance"/>
    /// can give it back), else the 429.
    /// </summary>
    public IResult? HitAnswerLimit(HttpContext http, out AnswerAllowance? allowance)
    {
        var key = Visitors.For(http);
        if (_answers.TryHit(key, out var retryAfter, out var stamp))
        {
            allowance = new AnswerAllowance(() => _answers.Refund(key, stamp));
            return null;
        }

        allowance = null;
        return Reject(http, RejectionReasons.AnswerLimit, "Too many answers: the limit is per visitor and per hour.", RetrySeconds(retryAfter));
    }

    public IResult? HitHybridLimit(HttpContext http) =>
        Hit(_hybrid, http, RejectionReasons.HybridLimit, "Too many hybrid searches: the limit is per visitor and per hour.");

    public IResult? HitRequestLimit(HttpContext http) =>
        Hit(_requests, http, RejectionReasons.RequestLimit, "Too many requests: slow down.");

    /// <summary>
    /// Takes one of the answer slots. The lease is released when the response has ended (or by hand); a null lease
    /// means all slots are busy and <paramref name="busy"/> is the 429.
    /// </summary>
    public AnswerSlot? TryEnterAnswer(HttpContext http, out IResult? busy)
    {
        if (Interlocked.Increment(ref _running) > _maxConcurrent)
        {
            Interlocked.Decrement(ref _running);
            busy = Reject(http, RejectionReasons.Busy, "The assistant is busy answering other questions. Try again in a few seconds.", 5);
            return null;
        }

        busy = null;
        return new AnswerSlot(() => Interlocked.Decrement(ref _running));
    }

    private IResult? Hit(VisitorWindows windows, HttpContext http, string reason, string detail)
    {
        if (windows.TryHit(Visitors.For(http), out var retryAfter, out _))
        {
            return null;
        }

        return Reject(http, reason, detail, RetrySeconds(retryAfter));
    }

    private static int RetrySeconds(TimeSpan retryAfter) => Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

    private IResult Reject(HttpContext http, string reason, string detail, int retryAfterSeconds)
    {
        Rejections.Count(reason);
        http.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Problem(
            type: RejectionReasons.TypeUri(reason), title: "Too many requests", detail: detail,
            statusCode: StatusCodes.Status429TooManyRequests);
    }
}

/// <summary>One used hourly answer. Refunding twice is harmless.</summary>
public sealed class AnswerAllowance(Action refund)
{
    private Action? _refund = refund;

    public void Refund() => Interlocked.Exchange(ref _refund, null)?.Invoke();
}

/// <summary>One of the concurrent answer slots; releasing twice is harmless.</summary>
public sealed class AnswerSlot(Action release)
{
    private Action? _release = release;

    public void Release() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

/// <summary>The request limit for every route, then the registration of the limits.</summary>
public static class RateLimitSetup
{
    public static IServiceCollection AddRateLimits(this IServiceCollection services)
    {
        services.AddSingleton(sp => LimitSettings.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<RejectionCounter>();
        services.AddSingleton<QuotaMeter>(sp => new QuotaMeter(sp.GetRequiredService<UsageLedger>()));
        services.AddSingleton<QuotaGuard>();
        services.AddSingleton<RateLimits>();
        return services;
    }

    /// <summary>After CORS, so a 429 keeps the CORS and security headers.</summary>
    public static void UseRequestLimit(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            var limits = context.RequestServices.GetRequiredService<RateLimits>();
            if (limits.HitRequestLimit(context) is { } rejected)
            {
                await rejected.ExecuteAsync(context);
                return;
            }

            await next(context);
        });
}
