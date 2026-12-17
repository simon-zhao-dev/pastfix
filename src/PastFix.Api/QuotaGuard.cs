using System.Globalization;
using System.IO.Pipelines;
using Microsoft.AspNetCore.Http.Features;

namespace PastFix.Api;

/// <summary>
/// The soft quota guard (plan 6.3). F1 stops the app with a 403 that has no CORS headers, which a browser reports as a
/// network failure. So at 80% of either daily quota (<c>Limits:CpuSecondsPerDay</c>, <c>Limits:BytesOutPerDay</c>) the
/// API stops answers and every search and lookup with a 503 the app can read, until 00:00 UTC. Health keeps answering.
/// </summary>
public sealed partial class QuotaGuard(
    QuotaMeter meter, LimitSettings limits, RejectionCounter rejections, TimeProvider time, ILogger<QuotaGuard>? logger = null)
{
    private int _acting;

    /// <summary>The share of a quota at which the guard acts.</summary>
    public const double Fraction = 0.8;

    /// <summary>The pause in force, or null while both quotas are under 80%.</summary>
    public Pause? Current()
    {
        var used = meter.Today();
        if (used.CpuMs < limits.CpuSecondsPerDay * 1000.0 * Fraction && used.BytesOut < limits.BytesOutPerDay * Fraction)
        {
            if (Interlocked.Exchange(ref _acting, 0) == 1 && logger is not null)
            {
                LogReleased(logger);
            }

            return null;
        }

        if (Interlocked.Exchange(ref _acting, 1) == 0 && logger is not null)
        {
            LogStopped(logger, (int)Math.Round(used.CpuMs / (limits.CpuSecondsPerDay * 10.0)),
                (int)Math.Round(used.BytesOut * 100.0 / limits.BytesOutPerDay));
        }

        var now = time.GetUtcNow();
        var reset = new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        var hours = Math.Max(1, (int)Math.Ceiling((reset - now).TotalHours));
        var unit = hours == 1 ? "hour" : "hours";
        return new Pause(PauseReasons.DailyQuota, reset,
            "The demo has used most of today's free Azure allowance and is resting until 00:00 UTC "
            + $"(in {hours.ToString(CultureInfo.InvariantCulture)} {unit}). Nothing is billed; it just stops.");
    }

    // Each change of state, once: counts only.
    [LoggerMessage(EventId = 1, EventName = "QuotaGuardStopped", Level = LogLevel.Warning,
        Message = "Quota guard stopped answers and search: CPU {CpuPercent}% and outbound data {BytesPercent}% of the daily quotas")]
    private static partial void LogStopped(ILogger logger, int cpuPercent, int bytesPercent);

    [LoggerMessage(EventId = 2, EventName = "QuotaGuardReleased", Level = LogLevel.Information,
        Message = "Quota guard released: both daily quotas are under 80% again")]
    private static partial void LogReleased(ILogger logger);

    /// <summary>The 503 when the guard is acting, counted as a rejection; null otherwise.</summary>
    public IResult? Reject(HttpContext http)
    {
        if (Current() is not { } pause)
        {
            return null;
        }

        rejections.Count(RejectionReasons.DailyQuota);
        if (pause.Until is { } until)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((until - time.GetUtcNow()).TotalSeconds));
            http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return Results.Problem(
            type: RejectionReasons.TypeUri(pause.Reason), title: "The demo is resting", detail: pause.Detail,
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

/// <summary>
/// Counts the bytes of every response, for the <see cref="QuotaMeter"/>; first in the pipeline so rejections count too.
/// It wraps the response body feature (as response compression does) and touches the stream or the writer only when
/// something writes, so it doesn't change how a response is produced.
/// </summary>
public sealed class QuotaCounting(RequestDelegate next, QuotaMeter meter)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var original = context.Features.Get<IHttpResponseBodyFeature>()!;
        var counting = new CountingBody(original);
        context.Features.Set<IHttpResponseBodyFeature>(counting);
        try
        {
            await next(context);
        }
        finally
        {
            context.Features.Set(original);
            meter.AddResponse(counting.Count);
        }
    }

    private sealed class CountingBody(IHttpResponseBodyFeature inner) : IHttpResponseBodyFeature
    {
        private long _count;
        private Stream? _stream;
        private PipeWriter? _writer;

        public long Count => Interlocked.Read(ref _count);

        public Stream Stream => _stream ??= new CountingStream(inner.Stream, this);

        public PipeWriter Writer => _writer ??= new CountingWriter(inner.Writer, this);

        public void DisableBuffering() => inner.DisableBuffering();

        public Task StartAsync(CancellationToken cancellationToken = default) => inner.StartAsync(cancellationToken);

        public Task CompleteAsync() => inner.CompleteAsync();

        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
            inner.SendFileAsync(path, offset, count, cancellationToken);

        public void Add(long bytes) => Interlocked.Add(ref _count, bytes);
    }

    private sealed class CountingWriter(PipeWriter inner, CountingBody body) : PipeWriter
    {
        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;

        public override long UnflushedBytes => inner.UnflushedBytes;

        public override void Advance(int bytes)
        {
            body.Add(bytes);
            inner.Advance(bytes);
        }

        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);

        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);

        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) => inner.FlushAsync(cancellationToken);

        public override void CancelPendingFlush() => inner.CancelPendingFlush();

        public override void Complete(Exception? exception = null) => inner.Complete(exception);
    }

    private sealed class CountingStream(Stream inner, CountingBody body) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            body.Add(count);
            inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            body.Add(buffer.Length);
            inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            body.Add(count);
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            body.Add(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }
}
