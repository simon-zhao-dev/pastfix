using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using PastFix.Storage;

namespace PastFix.Api;

/// <summary>One kind of request turned away, and how many.</summary>
public sealed record AdminRejection(string Reason, int Count);

/// <summary>
/// Today (UTC), with the figures the API holds in memory and has not flushed yet. <paramref name="IdsRemoved"/> counts
/// other clients' ticket IDs removed from answer prose (the same in <see cref="AdminDay"/> and <see cref="AdminClient"/>).
/// </summary>
public sealed record AdminToday(
    DateOnly Day, decimal CostUsd, decimal CapUsd, long CpuMs, long CpuLimitMs, long BytesOut, long BytesLimit, double GuardFraction,
    long Answers, long Answered, long Refused, long Failed, long Cancelled, long Abandoned, int Running, int PendingRows,
    IReadOnlyList<AdminRejection> Rejections, int NeonWakes, long DatabaseBytes, long IdsRemoved);

/// <summary>One UTC day. The times are over completed answers in the database (rows not flushed yet are in the counts, not here).</summary>
public sealed record AdminDay(
    DateOnly Day, long Answers, long Answered, long Refused, long Failed, long Cancelled, long Abandoned, decimal CostUsd,
    decimal? CostPerAnswer, double? FirstTokenP50Ms, double? FirstTokenP95Ms, double? TotalP50Ms, double? TotalP95Ms,
    long CpuMs, long BytesOut, long KeywordAnswers, long HybridAnswers, int Rejected, long IdsRemoved);

/// <summary>One client over the period.</summary>
public sealed record AdminClient(
    string ClientId, long Answers, long Answered, long Refused, long Failed, decimal CostUsd, decimal? CostPerAnswer, long IdsRemoved);

public sealed record AdminUsageResponse(AdminToday Today, IReadOnlyList<AdminDay> Days, IReadOnlyList<AdminClient> Clients);

/// <summary>The caller's own request, as the app sees it. Built from the request and thrown away: never stored or logged.</summary>
public sealed record AdminRequestInfo(string? RemoteAddress, string? ForwardedFor, string Scheme, bool ForwardedHeadersTrusted);

/// <summary>
/// The admin API: Microsoft Entra ID bearer tokens, for the one person the registration assigns the role to. Not
/// mapped unless <c>Admin:TenantId</c> is set.
/// </summary>
public static class AdminEndpoints
{
    public const string PolicyName = "Admin";
    public const string RoleName = "PastFix.Admin";
    public const string RequestInfoPath = "/api/admin/request-info";
    public const string ForwardedForItem = "pastfix.forwarded-for";
    public const int DefaultDays = 30;
    public const int MaxDays = 90;

    /// <summary>The stream test: one comment every 5 s for up to this many seconds, then one a minute until <see cref="StreamTestTotalSeconds"/>.</summary>
    public const int StreamTestMaxSeconds = 120;
    public const int StreamTestTotalSeconds = 300;

    public static IServiceCollection AddAdmin(this IServiceCollection services, IConfiguration config)
    {
        var admin = AdminOptions.From(config);
        services.AddSingleton(admin);
        if (!admin.Configured)
        {
            return services;
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.Authority = admin.Authority;
            options.Audience = admin.ApiClientId;
            // Keep the claim names as the token has them ("roles", "oid").
            options.MapInboundClaims = false;
            options.TokenValidationParameters.RoleClaimType = "roles";
            options.TokenValidationParameters.NameClaimType = "name";
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(2);
        });

        // The role and the object ID each catch a mistake in the other's setup.
        services.AddAuthorizationBuilder().AddPolicy(PolicyName, policy => policy
            .RequireAuthenticatedUser()
            .RequireRole(RoleName)
            .RequireAssertion(context => string.Equals(
                context.User.FindFirst("oid")?.Value, admin.ObjectId, StringComparison.OrdinalIgnoreCase)));
        return services;
    }

    /// <summary>After the request limit, before the endpoints.</summary>
    public static void UseAdmin(this WebApplication app)
    {
        if (app.Services.GetRequiredService<AdminOptions>().Configured)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }
    }

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<AdminOptions>();
        if (!options.Configured)
        {
            return app;
        }

        var admin = app.MapGroup("/api/admin").RequireAuthorization(PolicyName);

        admin.MapGet("/usage", async (
            int? days, TimeProvider time, UsageLedger ledger, QuotaMeter meter, RejectionCounter rejections, DailyCap cap,
            AnswerPauses pauses, DatabaseActivity database, LimitSettings limits, CancellationToken cancellationToken) =>
        {
            var count = days ?? DefaultDays;
            if (count is < 1 or > MaxDays)
            {
                return Results.Problem(
                    title: "Invalid days", detail: $"days must be from 1 to {MaxDays}.", statusCode: StatusCodes.Status400BadRequest);
            }

            // The schema is behind this build (migration 005's functions aren't there yet).
            if (pauses.UpdatePending)
            {
                return Results.Problem(
                    type: RejectionReasons.TypeUri(PauseReasons.UpdatePending), title: "The demo is being updated",
                    detail: AnswerPauses.UpdatePendingDetail, statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
            var from = today.AddDays(1 - count);
            // Visiting the page may wake the database: that is the design.
            var report = await database.RunAsync((source, ct) => UsageStore.AdminReportAsync(source, from, today, ct), cancellationToken);

            var response = AdminReports.Build(
                report, ledger.Pending, today, from, ledger.SpentToday, DailyCap.LimitUsd, meter.Today(),
                rejections.For(today), ledger.Reservations, database.WakesToday, limits);
            return Results.Ok(response);
        })
        .Produces<AdminUsageResponse>()
        .ProducesProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden)
        .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        // What the app sees of the caller's own request, to check how the front end forwards the address (the rate
        // limits key on it). Only this request: nothing is stored, logged or kept for the next one.
        admin.MapGet(RequestInfoPath["/api/admin".Length..], (HttpContext http, IConfiguration config) =>
        {
            var forwarded = http.Items[ForwardedForItem] as string ?? "";

            return Results.Ok(new AdminRequestInfo(
                http.Connection.RemoteIpAddress?.ToString(), forwarded.Length == 0 ? null : forwarded, http.Request.Scheme,
                config.GetValue<bool>(HostingSetup.TrustForwardedHeadersSetting)));
        })
        .Produces<AdminRequestInfo>()
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .ProducesProblem(StatusCodes.Status403Forbidden);

        // Task 16: is App Service's 230 second limit on idle time or on the whole response? Comments only, no model
        // call and no database: one every 5 s for `seconds` (default 120), then one a minute up to 5 minutes, then done.
        // Only when Admin:StreamTest is set; not part of the API contract.
        if (options.StreamTest)
        {
            admin.MapGet("/stream-test", StreamTestAsync).ExcludeFromDescription();
        }

        return app;
    }

    private static async Task<IResult> StreamTestAsync(HttpContext http, int? seconds, TimeProvider time, CancellationToken cancellationToken)
    {
        var fast = seconds ?? StreamTestMaxSeconds;
        if (fast is < 1 or > StreamTestMaxSeconds)
        {
            return Results.Problem(
                title: "Invalid seconds", detail: $"seconds must be from 1 to {StreamTestMaxSeconds}.", statusCode: StatusCodes.Status400BadRequest);
        }

        var ticks = new List<int>();
        for (var t = 5; t <= fast; t += 5)
        {
            ticks.Add(t);
        }

        for (var t = (ticks.Count > 0 ? ticks[^1] : 0) + 60; t <= StreamTestTotalSeconds; t += 60)
        {
            ticks.Add(t);
        }

        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        http.Response.ContentType = "text/event-stream";
        var started = time.GetTimestamp();
        try
        {
            await WriteAsync(http, ": start\n\n", cancellationToken);
            foreach (var tick in ticks)
            {
                var wait = TimeSpan.FromSeconds(tick) - time.GetElapsedTime(started);
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, time, cancellationToken);
                }

                await WriteAsync(http, $": {tick}s\n\n", cancellationToken);
            }

            await WriteAsync(http, $"event: done\ndata: {{\"seconds\":{(ticks.Count > 0 ? ticks[^1] : 0)}}}\n\n", cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller went away (or the front end cut the response): that is the result being measured.
        }

        return Results.Empty;
    }

    private static async Task WriteAsync(HttpContext http, string text, CancellationToken cancellationToken)
    {
        await http.Response.WriteAsync(text, cancellationToken);
        await http.Response.Body.FlushAsync(cancellationToken);
    }
}

/// <summary>Turns the database's report and the in-memory figures into the admin response.</summary>
public static class AdminReports
{
    private sealed class Totals
    {
        public long Answers, Answered, Refused, Failed, Cancelled, Abandoned, Keyword, Hybrid, IdsRemoved;
        public decimal Cost;

        public void Add(UsageReportRow row)
        {
            Answers += row.Answers;
            Answered += row.Answered;
            Refused += row.Refused;
            Failed += row.Failed;
            Cancelled += row.Cancelled;
            Abandoned += row.Abandoned;
            Cost += row.CostUsd;
            IdsRemoved += row.IdsRemoved;
            if (row.SearchMode == "hybrid") Hybrid += row.Answers; else Keyword += row.Answers;
        }

        // The same counts usage_report makes, for a row not flushed yet.
        public void Add(AnswerUsageRecord row)
        {
            Answers++;
            Answered += row.Status == "completed" && row.Refused == false ? 1 : 0;
            Refused += row.Refused == true ? 1 : 0;
            Failed += row.Status == "failed" ? 1 : 0;
            Cancelled += row.Status == "cancelled" && row.ErrorCode != "abandoned" ? 1 : 0;
            Abandoned += row.ErrorCode == "abandoned" ? 1 : 0;
            Cost += row.CostUsd ?? 0;
            IdsRemoved += row.IdsRemoved ?? 0;
            if (row.SearchMode == "hybrid") Hybrid++; else Keyword++;
        }
    }

    /// <param name="spentToday">The ledger's figure for today: it holds the unflushed cost too.</param>
    public static AdminUsageResponse Build(
        AdminReport report, IReadOnlyList<AnswerUsageRecord> pending, DateOnly today, DateOnly from, decimal spentToday,
        decimal capUsd, QuotaTotals quotaToday, IReadOnlyDictionary<string, int> rejectionsToday, int running, int wakes,
        LimitSettings limits)
    {
        var inRange = pending.Where(p => DayOf(p) >= from && DayOf(p) <= today).ToList();
        var byDay = new Dictionary<DateOnly, Totals>();
        var byClient = new Dictionary<string, Totals>(StringComparer.Ordinal);
        foreach (var row in report.Usage)
        {
            Of(byDay, row.Day).Add(row);
            Of(byClient, row.ClientId).Add(row);
        }

        foreach (var row in inRange)
        {
            Of(byDay, DayOf(row)).Add(row);
            Of(byClient, row.ClientId).Add(row);
        }

        // Day totals from the database, then today's from memory when they are larger (memory has what isn't flushed).
        var quota = report.Quota.ToDictionary(q => q.Day, q => (q.CpuMs, q.BytesOut));
        var current = quota.GetValueOrDefault(today);
        quota[today] = (Math.Max(current.CpuMs, quotaToday.CpuMs), Math.Max(current.BytesOut, quotaToday.BytesOut));

        var rejected = new Dictionary<DateOnly, Dictionary<string, int>>();
        foreach (var r in report.Rejections)
        {
            if (!rejected.TryGetValue(r.Day, out var reasons))
            {
                rejected[r.Day] = reasons = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            reasons[r.Reason] = r.Count;
        }

        var todayReasons = rejected.GetValueOrDefault(today) ?? [];
        foreach (var (reason, count) in rejectionsToday)
        {
            todayReasons[reason] = Math.Max(todayReasons.GetValueOrDefault(reason), count);
        }

        rejected[today] = todayReasons;

        var times = report.Times.ToDictionary(t => t.Day);
        var days = new List<AdminDay>();
        for (var day = from; day <= today; day = day.AddDays(1))
        {
            var t = byDay.GetValueOrDefault(day) ?? new Totals();
            times.TryGetValue(day, out var time);
            var (cpu, bytes) = quota.GetValueOrDefault(day);
            days.Add(new AdminDay(
                day, t.Answers, t.Answered, t.Refused, t.Failed, t.Cancelled, t.Abandoned, t.Cost, PerAnswer(t.Cost, t.Answered),
                time?.FirstTokenP50Ms, time?.FirstTokenP95Ms, time?.TotalP50Ms, time?.TotalP95Ms, cpu, bytes, t.Keyword, t.Hybrid,
                rejected.GetValueOrDefault(day)?.Values.Sum() ?? 0, t.IdsRemoved));
        }

        var clients = byClient.OrderBy(c => c.Key, StringComparer.Ordinal)
            .Select(c => new AdminClient(c.Key, c.Value.Answers, c.Value.Answered, c.Value.Refused, c.Value.Failed, c.Value.Cost,
                PerAnswer(c.Value.Cost, c.Value.Answered), c.Value.IdsRemoved))
            .ToList();

        var d = byDay.GetValueOrDefault(today) ?? new Totals();
        var todayFigures = new AdminToday(
            today, spentToday, capUsd, quota[today].CpuMs, limits.CpuSecondsPerDay * 1000L, quota[today].BytesOut, limits.BytesOutPerDay,
            QuotaGuard.Fraction, d.Answers, d.Answered, d.Refused, d.Failed, d.Cancelled, d.Abandoned, running, pending.Count,
            [.. todayReasons.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new AdminRejection(r.Key, r.Value))],
            wakes, report.DatabaseBytes, d.IdsRemoved);
        return new AdminUsageResponse(todayFigures, days, clients);
    }

    private static DateOnly DayOf(AnswerUsageRecord row) => DateOnly.FromDateTime(row.CreatedAt.UtcDateTime);

    // Model cost divided by the answers that were answered (completed, not refused).
    private static decimal? PerAnswer(decimal cost, long answered) => answered == 0 ? null : cost / answered;

    private static Totals Of<TKey>(Dictionary<TKey, Totals> map, TKey key) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var totals))
        {
            map[key] = totals = new Totals();
        }

        return totals;
    }
}
