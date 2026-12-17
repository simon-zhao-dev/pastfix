using System.Diagnostics;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>
/// What the app has used of App Service F1's daily quotas (plan 6.3): process CPU time and bytes sent. The day's totals
/// live in the <see cref="UsageLedger"/>, which keeps them in the state file (saved at most every 60 seconds) and sends
/// them to the database with each flush, so a restart carries on from the saved totals and a new UTC day starts at zero.
/// CPU is read from the process, counted from the process's start, so startup is included; the front end's own
/// overhead is invisible to the app. Bytes are the response bodies plus <see cref="ResponseOverheadBytes"/> each.
/// </summary>
public sealed class QuotaMeter(UsageLedger ledger, Func<TimeSpan>? processorTime = null)
{
    /// <summary>The status line, headers and TLS framing of one response, which the body count doesn't see.</summary>
    public const int ResponseOverheadBytes = 400;

    private readonly Lock _lock = new();
    private readonly Func<TimeSpan> _cpu = processorTime ?? (() => Process.GetCurrentProcess().TotalProcessorTime);
    private TimeSpan _counted = TimeSpan.Zero;

    /// <summary>Today's totals, with the CPU used since the last look added.</summary>
    public QuotaTotals Today() => Add(0);

    /// <summary>Counts one finished response of <paramref name="bodyBytes"/> bytes, with the per-response overhead.</summary>
    public void AddResponse(long bodyBytes) => Add(bodyBytes + ResponseOverheadBytes);

    private QuotaTotals Add(long bytes)
    {
        lock (_lock)
        {
            var used = _cpu();
            var wholeMs = (long)(used - _counted).TotalMilliseconds;
            if (wholeMs > 0)
            {
                _counted += TimeSpan.FromMilliseconds(wholeMs);
            }

            var today = ledger.Quota;
            if (wholeMs <= 0 && bytes == 0)
            {
                return today;
            }

            today = new QuotaTotals(today.CpuMs + Math.Max(0, wholeMs), today.BytesOut + bytes);
            ledger.RecordQuota(today);
            return today;
        }
    }
}
