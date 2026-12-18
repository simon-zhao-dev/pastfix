using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using PastFix.Api;
using PastFix.Assistant;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>
/// The usage ledger and the daily cap (plans 3.5, 4.6 and 6.3): finished answers are in the state file before done,
/// written through only while the database is awake, flushed within 30 minutes otherwise, and the cap survives a restart.
/// </summary>
public class UsageLedgerTests
{
    private const string OutlookQuestion = "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.";

    [Fact]
    public async Task Finished_answer_is_in_the_state_file_before_done_is_sent()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Asleep(time);

        using var request = new HttpRequestMessage(HttpMethod.Post, Url("dental-clinic")) { Content = JsonContent.Create(new { question = OutlookQuestion }) };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        Guid? answerId = null;
        DemoState? atDone = null;
        await foreach (var e in SseReader.ReadAsync(stream))
        {
            if (e.Event == "sources")
            {
                answerId = e.Data.GetProperty("answerId").GetGuid();
            }

            if (e.Event == "done")
            {
                // Read the moment done arrives, before the rest of the response.
                atDone = await StateFile.ReadAsync(dir);
                break;
            }
        }

        Assert.NotNull(atDone);
        var row = Assert.Single(atDone.Pending);
        Assert.Equal((answerId!.Value, "completed", (decimal?)0.0002m), (row.Id, row.Status, row.CostUsd));
        Assert.Equal(0.0002m, atDone.ModelCostUsd);
    }

    [Fact]
    public async Task Rows_are_written_through_when_the_database_is_awake()
    {
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat };
        await factory.InitializeAsync();

        // Startup read the database, so it is awake.
        await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.Equal("completed", Assert.Single(await UsageRowsAsync(factory)).Status);
        Assert.Empty(factory.Ledger.Pending);
        Assert.Empty((await StateFile.ReadAsync(dir))!.Pending);
    }

    [Fact]
    public async Task Rows_are_batched_when_the_database_slept_and_flushed_within_30_minutes()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Asleep(time);

        await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        await AnswerAsync(http, "dental-clinic", "zzqx flibbertigibbet");

        Assert.Empty(await UsageRowsAsync(factory));
        Assert.Equal(2, (await StateFile.ReadAsync(dir))!.Pending.Count);
        var connections = factory.Connections;

        time.Advance(UsageFlusher.FlushEvery);

        Assert.True(await Eventually(async () => (await UsageRowsAsync(factory)).Count == 2));
        Assert.True(await Eventually(async () => (await StateFile.ReadAsync(dir))!.Pending.Count == 0));
        Assert.True(factory.Connections <= connections + 1, "One flush, one connection.");
    }

    [Fact]
    public async Task Flush_waits_until_the_oldest_unflushed_item_is_30_minutes_old()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Asleep(time);
        await Minutes(time, 10);
        await AnswerAsync(http, "dental-clinic", OutlookQuestion);

        // The minute ticks run (one passes 30 minutes after the start), but the row is only 25 minutes old: nothing goes
        // out yet.
        await Minutes(time, 25);
        Assert.Empty(await UsageRowsAsync(factory));

        await Minutes(time, 5);
        Assert.True(await Eventually(async () => (await UsageRowsAsync(factory)).Count == 1));
        Assert.True(await Eventually(async () => (await StateFile.ReadAsync(dir))!.Pending.Count == 0));
    }

    [Fact]
    public async Task Short_visit_is_flushed_by_the_next_start_once_it_is_30_minutes_old()
    {
        // F1 unloads after 20 idle minutes, so a short visit never reaches a 30 minute tick: the next start flushes it,
        // in the background once it serves.
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        var time = new FakeTimeProvider(Noon());
        DatabaseLogins logins;
        Guid loadId;
        await using (var visit = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time })
        {
            await visit.InitializeAsync();
            var http = visit.CreateClient();
            Asleep(time);
            await AnswerAsync(http, "dental-clinic", OutlookQuestion);
            await Minutes(time, 20);
            Assert.Empty(await UsageRowsAsync(visit));
            logins = visit.DatabaseLogins;
            loadId = await visit.DatabaseLoadIdAsync();
        }

        // 25 minutes after the answer: too soon, and a snapshot start touches nothing.
        await using (var early = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddMinutes(30)) })
        {
            await early.InitializeAsync();
            early.CreateClient();
            Assert.Equal(0, early.Connections);
            Assert.Single(early.Ledger.Pending);
        }

        await using var later = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddHours(3)) };
        await later.InitializeAsync();
        later.CreateClient();

        Assert.True(await Eventually(async () => (await StateFile.ReadAsync(dir))!.Pending.Count == 0));
        Assert.Equal("completed", Assert.Single(await UsageRowsAsync(later)).Status);
        Assert.Empty(later.Ledger.Pending);
        var state = (await StateFile.ReadAsync(dir))!;
        Assert.Empty(state.Pending);
        Assert.Equal(Noon().AddHours(3), state.LastFlush);
    }

    [Fact]
    public async Task Next_start_waits_30_minutes_after_the_last_flush()
    {
        // At most 48 wakes a day: a start that finds old rows but a flush less than 30 minutes ago leaves them.
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        var time = new FakeTimeProvider(Noon());
        DatabaseLogins logins;
        Guid loadId;
        await using (var visit = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time })
        {
            await visit.InitializeAsync();
            var http = visit.CreateClient();
            Asleep(time);
            await AnswerAsync(http, "dental-clinic", OutlookQuestion);
            logins = visit.DatabaseLogins;
            loadId = await visit.DatabaseLoadIdAsync();
        }

        var state = (await StateFile.ReadAsync(dir))!;
        await StateFile.WriteAsync(dir, state with { LastFlush = Noon().AddMinutes(50) });

        await using var restarted = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddMinutes(60)) };
        await restarted.InitializeAsync();
        restarted.CreateClient();

        Assert.Equal(0, restarted.Connections);
        Assert.Single(restarted.Ledger.Pending);
    }

    [Fact]
    public async Task Cold_start_serves_without_waiting_for_the_startup_flush()
    {
        // The flush a start finds due runs once the app serves: the visitor whose request started the app never waits
        // for Neon to wake.
        var (dir, logins, loadId) = await VisitThatLeavesARowAsync();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var later = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddHours(3)),
            BeforeConnect = async () =>
            {
                reached.TrySetResult();
                await release.Task;
            }
        };
        await later.InitializeAsync();
        try
        {
            // Startup that waited for the flush would never finish while the flush's database call is held.
            var health = await Task.Run(() => later.CreateClient().GetAsync("/api/health")).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(later.Ledger.Pending);
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True(await Eventually(async () => (await UsageRowsAsync(later)).Count == 1));
        Assert.True(await Eventually(async () => (await StateFile.ReadAsync(dir))!.Pending.Count == 0));
    }

    [Fact]
    public async Task Failed_flush_holds_off_the_next_one_for_30_minutes_even_across_a_restart()
    {
        var (dir, logins, loadId) = await VisitThatLeavesARowAsync();
        var attempt = Noon().AddHours(3);
        string crashed;
        await using (var failing = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(attempt),
            BeforeConnect = () => throw new NpgsqlException("The database can't be reached (test).")
        })
        {
            await failing.InitializeAsync();
            failing.CreateClient();

            // The attempt's time is on disk at once, not only at the next save or at shutdown...
            Assert.True(await Eventually(async () => (await StateFile.ReadAsync(dir))!.LastFlush == attempt));
            Assert.Single(failing.Ledger.Pending);

            // ...so a process that dies here, before any shutdown hook, leaves it behind.
            crashed = DemoApiFactory.CopyStateDir(dir);
        }

        // 20 minutes after the failed attempt: the restart leaves the row alone.
        await using (var soon = new DemoApiFactory { StateDir = crashed, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(attempt.AddMinutes(20)) })
        {
            await soon.InitializeAsync();
            await soon.CreateClient().GetAsync("/api/health");
            await Task.Delay(500);
            Assert.Equal(0, soon.Connections);
            Assert.Single(soon.Ledger.Pending);
        }

        // 30 minutes after it: the next start flushes.
        await using var later = new DemoApiFactory { StateDir = crashed, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(attempt.AddMinutes(30)) };
        await later.InitializeAsync();
        later.CreateClient();
        Assert.True(await Eventually(async () => (await UsageRowsAsync(later)).Count == 1));
    }

    [Fact]
    public async Task Quota_totals_alone_wait_12_hours_but_rejections_still_go_in_30_minutes()
    {
        // 01:00, so the 12 hours stay inside one UTC day.
        var time = new FakeTimeProvider(Noon().AddHours(-11));
        await using var factory = new DemoApiFactory { StateDir = DemoApiFactory.NewStateDir(), Time = time };
        await factory.InitializeAsync();
        factory.CreateClient();
        Asleep(time);
        await factory.Ledger.FlushAsync();
        var flushed = factory.Ledger.LastFlush;

        // Only the quota totals changed, as App Service's health-check pings change them every minute: the minute
        // checks of the next 11 hours wake nothing...
        factory.Ledger.RecordQuota(new QuotaTotals(1200, 50000));
        await Minutes(time, 11 * 60);
        Assert.Equal(flushed, factory.Ledger.LastFlush);

        // ...and once the change is 12 hours old, the totals go.
        await Minutes(time, 61);
        Assert.True(await Eventually(() => Task.FromResult(factory.Ledger.LastFlush != flushed)));
        Assert.Equal((1200L, 50000L), await QuotaAsync(factory));

        // A rejection still goes within the 30 minutes.
        flushed = factory.Ledger.LastFlush;
        factory.Services.GetRequiredService<RejectionCounter>().Count(RejectionReasons.Busy);
        await Minutes(time, 29);
        Assert.Equal(flushed, factory.Ledger.LastFlush);
        await Minutes(time, 3);
        Assert.True(await Eventually(() => Task.FromResult(factory.Ledger.LastFlush != flushed)));
        Assert.Equal(1, (await DemoApiFactory.TotalsAsync(factory.DatabaseLogins)).Busy);
    }

    private static async Task<(long CpuMs, long BytesOut)> QuotaAsync(DemoApiFactory factory)
    {
        var (_, _, cpuMs, bytesOut, _) = await DemoApiFactory.TotalsAsync(factory.DatabaseLogins);
        return (cpuMs, bytesOut);
    }

    [Fact]
    public async Task Earlier_days_counters_survive_a_restart_after_midnight()
    {
        var evening = Noon().AddHours(11).AddMinutes(40);
        var dir = DemoApiFactory.NewStateDir();
        DatabaseLogins logins;
        Guid loadId;
        await using (var factory = new DemoApiFactory { StateDir = dir, Time = new FakeTimeProvider(evening) })
        {
            await factory.InitializeAsync();
            factory.CreateClient();
            var rejections = factory.Services.GetRequiredService<RejectionCounter>();
            rejections.Count(RejectionReasons.Busy);
            rejections.Count(RejectionReasons.Busy);
            factory.Ledger.RecordQuota(new QuotaTotals(41200, 9120000));
            await factory.Ledger.SaveAsync();
            logins = factory.DatabaseLogins;
            loadId = await factory.DatabaseLoadIdAsync();
        }

        // A start after midnight writes the state file for the new day, before anything was flushed...
        await using (var afterMidnight = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(evening.AddMinutes(25)) })
        {
            await afterMidnight.InitializeAsync();
            afterMidnight.CreateClient();
            Assert.Equal(0, afterMidnight.Connections);
        }

        // ...and the next start still has yesterday's totals to send.
        await using var next = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(evening.AddMinutes(26)) };
        await next.InitializeAsync();
        next.CreateClient();
        Assert.True(await next.Ledger.FlushAsync());

        var (_, _, cpuMs, bytesOut, busy) = await DemoApiFactory.TotalsAsync(logins);
        Assert.Equal((41200L, 9120000L, 2), (cpuMs, bytesOut, busy));
    }

    [Fact]
    public async Task Neon_wakes_today_survive_a_restart()
    {
        var dir = DemoApiFactory.NewStateDir();
        DatabaseLogins logins;
        Guid loadId;
        await using (var first = new DemoApiFactory { StateDir = dir, Time = new FakeTimeProvider(Noon()) })
        {
            await first.InitializeAsync();
            first.CreateClient();
            // Startup read the database: the first wake of the day.
            Assert.Equal(1, first.Services.GetRequiredService<DatabaseActivity>().WakesToday);
            logins = first.DatabaseLogins;
            loadId = await first.DatabaseLoadIdAsync();
        }

        await using (var second = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddHours(1)) })
        {
            await second.InitializeAsync();
            second.CreateClient();
            var database = second.Services.GetRequiredService<DatabaseActivity>();
            Assert.Equal(0, second.Connections);
            Assert.Equal(1, database.WakesToday);

            // An admin visit an hour later wakes it again.
            await database.TouchAsync();
            Assert.Equal(2, database.WakesToday);
        }

        // The next UTC day starts at zero.
        await using var tomorrow = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, Time = new FakeTimeProvider(Noon().AddDays(1)) };
        await tomorrow.InitializeAsync();
        tomorrow.CreateClient();
        Assert.Equal(0, tomorrow.Services.GetRequiredService<DatabaseActivity>().WakesToday);
    }

    [Fact]
    public async Task State_file_that_cannot_be_written_pauses_answers_until_it_can()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Asleep(time);

        // A directory where the write's temporary file goes: every write fails, as on a broken or full share.
        var blocker = Path.Combine(dir, StateFile.FileName + ".tmp");
        Directory.CreateDirectory(blocker);
        var events = await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");
        var refused = await PostAsync(http, "dental-clinic", OutlookQuestion);
        var search = await http.GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook");

        // The answer that was already streamed ends normally; the next ones wait.
        Assert.Equal("done", events[^1].Event);
        Assert.Equal((false, null, PauseReasons.StateUnwritable), (health!.Answers, health.PausedUntil, health.PauseReason));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("urn:pastfix:problem:state-unwritable", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString());
        Assert.Single(chat.Calls);
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);

        // The 60 second save tries again; once it works, answers resume and the row is on disk.
        Directory.Delete(blocker);
        time.Advance(UsageFlusher.SaveEvery);
        Assert.True(await Eventually(async () => (await http.GetFromJsonAsync<HealthResponse>("/api/health"))!.PauseReason is null));
        Assert.Single((await StateFile.ReadAsync(dir))!.Pending);
    }

    [Fact]
    public async Task Cap_survives_a_restart()
    {
        var dir = DemoApiFactory.NewStateDir();
        var first = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.24m), Finish("stop"));
        DatabaseLogins logins;
        await using (var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = first, Time = new FakeTimeProvider(Noon()) })
        {
            await factory.InitializeAsync();
            await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);
            Assert.Equal(0.24m, factory.Ledger.SpentToday);
            logins = factory.DatabaseLogins;
        }

        var second = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0099m), Finish("stop"));
        await using var restarted = new DemoApiFactory { StateDir = dir, Logins = logins, ScriptedChat = second, Time = new FakeTimeProvider(Noon().AddMinutes(30)) };
        await restarted.InitializeAsync();
        var http = restarted.CreateClient();

        // $0.24 + the $0.0005 reserve fits under $0.25; afterwards $0.2499 + $0.0005 would pass it.
        await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        var refused = await PostAsync(http, "dental-clinic", OutlookQuestion);
        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");
        var search = await http.GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("urn:pastfix:problem:daily-cap", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString());
        Assert.Equal(11.5 * 3600, refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        Assert.Single(second.Calls);
        Assert.Equal(1, restarted.Services.GetRequiredService<RejectionCounter>().Today(RejectionReasons.DailyCap));
        Assert.Equal((false, Noon().Date.AddDays(1), PauseReasons.DailyCap), (health!.Answers, health.PausedUntil!.Value.UtcDateTime, health.PauseReason));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
    }

    [Fact]
    public async Task Restart_without_a_shutdown_hook_loses_no_finished_answer()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        string crashed;
        DatabaseLogins logins;
        await using (var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time })
        {
            await factory.InitializeAsync();
            var http = factory.CreateClient();
            Asleep(time);
            await AnswerAsync(http, "dental-clinic", OutlookQuestion);
            Assert.Empty(await UsageRowsAsync(factory));

            // What the process leaves if it dies here, before any shutdown hook.
            crashed = DemoApiFactory.CopyStateDir(dir);
            logins = factory.DatabaseLogins;
        }

        await using var restarted = new DemoApiFactory { StateDir = crashed, Logins = logins };
        await restarted.InitializeAsync();
        restarted.CreateClient();

        // The restart read the database (no PASTFIX_LOAD_ID), so it was awake and the row went out once the app served.
        Assert.True(await Eventually(() => Task.FromResult(restarted.Ledger.Pending.Count == 0)));
        var row = Assert.Single(await UsageRowsAsync(restarted));
        Assert.Equal(("dental-clinic", "completed", 0.0002m), (row.ClientId, row.Status, row.CostUsd));
        Assert.Equal(0.0002m, restarted.Ledger.SpentToday);
        Assert.Empty(restarted.Ledger.Pending);
    }

    [Fact]
    public async Task Flush_is_idempotent_after_a_crash_between_commit_and_file_write()
    {
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        string beforeFlush;
        DatabaseLogins logins;
        await using (var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time })
        {
            await factory.InitializeAsync();
            var http = factory.CreateClient();
            Asleep(time);
            await AnswerAsync(http, "dental-clinic", OutlookQuestion);
            var rejections = factory.Services.GetRequiredService<RejectionCounter>();
            rejections.Count(RejectionReasons.Busy);
            rejections.Count(RejectionReasons.Busy);
            factory.Ledger.RecordQuota(new QuotaTotals(41200, 9120000));
            await factory.Ledger.SaveAsync();
            beforeFlush = DemoApiFactory.CopyStateDir(dir);
            logins = factory.DatabaseLogins;

            // The flush commits; then the process dies before the state file is rewritten.
            Assert.True(await factory.Ledger.FlushAsync());
        }

        Assert.Equal((1L, 0.0002m, 41200L, 9120000L, 2), await DemoApiFactory.TotalsAsync(logins));

        // The restart finds the rows and counts still pending, and sends them again.
        await using var restarted = new DemoApiFactory { StateDir = beforeFlush, Logins = logins };
        await restarted.InitializeAsync();
        restarted.CreateClient();

        Assert.True(await Eventually(() => Task.FromResult(restarted.Ledger.Pending.Count == 0)));
        Assert.False(await restarted.Ledger.FlushAsync());
        Assert.Equal((1L, 0.0002m, 41200L, 9120000L, 2), await DemoApiFactory.TotalsAsync(logins));
    }

    [Fact]
    public async Task State_file_holds_no_text()
    {
        const string CanaryQuestion = "Outlook sync canary-question-7731: new emails not showing in Outlook";
        const string CanaryAnswer = "canary-answer-5518";
        var time = new FakeTimeProvider(Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text($"{CanaryAnswer} Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Asleep(time);
        http.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.77");

        var events = await AnswerAsync(http, "dental-clinic", CanaryQuestion);
        await PostAsync(http, "dental-clinic", "");
        await factory.Ledger.SaveAsync();

        Assert.Contains(CanaryAnswer, Text(events));
        Assert.Single(chat.Calls);
        var text = await File.ReadAllTextAsync(Path.Combine(dir, StateFile.FileName));
        Assert.Single((await StateFile.ReadAsync(dir))!.Pending);
        foreach (var secret in new[] { "canary-question", "canary-answer", "Outlook", "DC-1042", "203.0.113.77", "Recreate" })
        {
            Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    // A visit at noon whose answer finishes while the database sleeps: the row is left pending in the state file.
    private static async Task<(string Dir, DatabaseLogins Logins, Guid LoadId)> VisitThatLeavesARowAsync()
    {
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 20, 0.0002m), Finish("stop"));
        var time = new FakeTimeProvider(Noon());
        await using var visit = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await visit.InitializeAsync();
        var http = visit.CreateClient();
        Asleep(time);
        await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        Assert.Empty(await UsageRowsAsync(visit));
        return (dir, visit.DatabaseLogins, await visit.DatabaseLoadIdAsync());
    }

    // Advances fake time a minute at a time, so each minute tick of the flusher runs and settles.
    private static async Task Minutes(FakeTimeProvider time, int minutes)
    {
        for (var i = 0; i < minutes; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(10);
        }
    }

    // Fake time starts at noon today (UTC), so the day doesn't change during a test.
    internal static DateTimeOffset Noon() => new(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);

    // Past the 4 minutes since startup's read: the database is taken to be asleep, so rows wait for a flush.
    internal static void Asleep(FakeTimeProvider time) => time.Advance(DatabaseActivity.AwakeWindow + TimeSpan.FromSeconds(1));

    internal static async Task<bool> Eventually(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(20);
        }

        return true;
    }
}
