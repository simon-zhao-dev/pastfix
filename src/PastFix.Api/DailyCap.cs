namespace PastFix.Api;

/// <summary>
/// The daily model cap (plan 6.3): $0.25 a UTC day. The figure is today's finished answers' cost from the
/// <see cref="UsageLedger"/> (which the state file carries across restarts), plus $0.0005 for each answer still
/// running: the worst case of one answer (600 output tokens at $0.20/M plus about 4,000 input tokens at $0.075/M).
/// </summary>
public sealed class DailyCap(UsageLedger ledger, TimeProvider time)
{
    public const decimal LimitUsd = 0.25m;

    public const decimal ReservePerAnswerUsd = 0.0005m;

    /// <summary>Reserves one answer's worst case, or null when it would take the day past the cap.</summary>
    public CapReservation? TryReserve() => ledger.TryReserve(LimitUsd, ReservePerAnswerUsd);

    /// <summary>Whether the next answer would be refused, from finished answers alone (what health reports).</summary>
    public bool IsReached => ledger.SpentToday + ReservePerAnswerUsd > LimitUsd;

    /// <summary>00:00 UTC tomorrow, when the cap starts again.</summary>
    public DateTimeOffset NextReset
    {
        get
        {
            var now = time.GetUtcNow().UtcDateTime;
            return new DateTimeOffset(now.Date.AddDays(1), TimeSpan.Zero);
        }
    }
}

/// <summary>Why answers (or, for the quota, everything but health) are paused. The values are problem type suffixes.</summary>
public static class PauseReasons
{
    public const string DailyCap = RejectionReasons.DailyCap;
    public const string DatabasePaused = "database-paused";
    public const string UpdatePending = "update-pending";
    public const string StateUnwritable = "state-unwritable";
    public const string DailyQuota = RejectionReasons.DailyQuota;
}

/// <summary>A pause, for /api/health and the answer route. <paramref name="Until"/> is null when the end isn't known.</summary>
public sealed record Pause(string Reason, DateTimeOffset? Until, string Detail);

/// <summary>
/// What pauses answers right now, without touching the database: an update pending (the schema is behind), the
/// database unreachable at startup, a state file that can't be written, or the daily cap. Search keeps working
/// through all four.
/// </summary>
public sealed class AnswerPauses(DailyCap cap, DatabaseActivity database, UsageLedger ledger)
{
    public const string UpdatePendingDetail = "The demo is being updated; answers are back shortly. Search works meanwhile.";

    public const string DatabasePausedDetail =
        "Answers are paused because the demo's database can't be reached, so usage can't be recorded. Search works meanwhile.";

    public const string StateUnwritableDetail =
        "Answers are paused because the demo can't record their usage right now; they come back shortly. Search works meanwhile.";

    public const string DailyCapDetail = "Today's budget for AI answers is used; answers come back at 00:00 UTC. Search works meanwhile.";

    /// <summary>Set by startup when PASTFIX_SCHEMA_VERSION is behind the schema this build needs (degraded mode).</summary>
    public bool UpdatePending { get; set; }

    /// <summary>The pause in force, the first that applies in the order above; null when answers aren't paused.</summary>
    public Pause? Current() =>
        UpdatePending ? new Pause(PauseReasons.UpdatePending, null, UpdatePendingDetail)
        : database.Paused ? new Pause(PauseReasons.DatabasePaused, null, DatabasePausedDetail)
        : ledger.StateUnwritable ? new Pause(PauseReasons.StateUnwritable, null, StateUnwritableDetail)
        : cap.IsReached ? new Pause(PauseReasons.DailyCap, cap.NextReset, DailyCapDetail)
        : null;

    /// <summary>The 503 for a pause, typed so the app can tell it apart; Retry-After when the end is known.</summary>
    public static IResult Problem(HttpContext http, Pause pause, TimeProvider time)
    {
        if (pause.Until is { } until)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((until - time.GetUtcNow()).TotalSeconds));
            http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return Results.Problem(
            type: RejectionReasons.TypeUri(pause.Reason), title: "Answers are paused", detail: pause.Detail,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}
