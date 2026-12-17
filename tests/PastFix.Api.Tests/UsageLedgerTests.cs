using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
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

        // The restart read the database (no PASTFIX_LOAD_ID), so it was awake and the row went out at once.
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

        Assert.Empty(restarted.Ledger.Pending);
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
