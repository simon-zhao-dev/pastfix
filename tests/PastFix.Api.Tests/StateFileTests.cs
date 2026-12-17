using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PastFix.Api;
using PastFix.Assistant;
using PastFix.Storage;

namespace PastFix.Api.Tests;

/// <summary>The state file under /home (plan 4.6) and the ledger's day, without a database.</summary>
public class StateFileTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task State_round_trips_through_the_file()
    {
        var dir = DemoApiFactory.NewStateDir();
        var state = State(0.0312m, Row(0.000098m));

        await StateFile.WriteAsync(dir, state);
        var read = await StateFile.ReadAsync(dir);

        Assert.NotNull(read);
        Assert.Equal((state.Day, state.ModelCostUsd, state.Quota, state.LastDatabaseTouch), (read.Day, read.ModelCostUsd, read.Quota, read.LastDatabaseTouch));
        Assert.Equal(state.Rejections, read.Rejections);
        Assert.Equal(state.Pending, read.Pending);
    }

    [Fact]
    public async Task Torn_state_file_falls_back_to_prev()
    {
        var dir = DemoApiFactory.NewStateDir();
        var first = State(0.01m);
        var second = State(0.02m);
        await StateFile.WriteAsync(dir, first);
        await StateFile.WriteAsync(dir, second);
        var path = Path.Combine(dir, StateFile.FileName);
        var bytes = await File.ReadAllBytesAsync(path);

        // Half a file, as a write cut off on the network share would leave it.
        await File.WriteAllBytesAsync(path, bytes[..(bytes.Length / 2)]);
        Assert.Equal(0.01m, (await StateFile.ReadAsync(dir))!.ModelCostUsd);

        // Whole, but with one changed digit: the hash doesn't match, so it is not trusted either.
        await File.WriteAllTextAsync(path, System.Text.Encoding.UTF8.GetString(bytes).Replace("0.02", "0.00", StringComparison.Ordinal));
        Assert.Equal(0.01m, (await StateFile.ReadAsync(dir))!.ModelCostUsd);
    }

    [Fact]
    public async Task Without_a_good_copy_there_is_no_state()
    {
        var dir = DemoApiFactory.NewStateDir();
        Assert.Null(await StateFile.ReadAsync(dir));
        Assert.False(StateFile.Exists(dir));

        await File.WriteAllTextAsync(Path.Combine(dir, StateFile.FileName), "{\"format\":1");
        await File.WriteAllTextAsync(Path.Combine(dir, StateFile.FileName + ".prev"), "");

        Assert.Null(await StateFile.ReadAsync(dir));
        Assert.True(StateFile.Exists(dir));
    }

    [Fact]
    public async Task New_utc_day_resets_spend_but_keeps_pending_rows()
    {
        var time = new FakeTimeProvider(Noon);
        var dir = DemoApiFactory.NewStateDir();
        var (ledger, rejections) = Ledger(dir, time);
        var yesterday = State(0.2m, Row(0.001m)) with { Day = DateOnly.FromDateTime(Noon.UtcDateTime).AddDays(-1) };

        // A state file from yesterday: no spend, quota or rejections for today, but the unflushed row stays.
        ledger.Restore(yesterday);
        Assert.Equal(0m, ledger.SpentToday);
        Assert.Equal(QuotaTotals.Zero, ledger.Quota);
        Assert.Equal(0, rejections.Today("busy"));
        Assert.Equal(yesterday.Pending, ledger.Pending);

        // And the same while running: spend today, then midnight passes.
        await Finish(ledger, 0.003m);
        Assert.Equal(0.003m, ledger.SpentToday);
        time.Advance(TimeSpan.FromHours(12));

        Assert.Equal(0m, ledger.SpentToday);
        Assert.Equal(2, ledger.Pending.Count);
        await ledger.SaveAsync();
        var saved = (await StateFile.ReadAsync(dir))!;
        Assert.Equal((DateOnly.FromDateTime(Noon.UtcDateTime).AddDays(1), 0m, 2), (saved.Day, saved.ModelCostUsd, saved.Pending.Count));
    }

    [Fact]
    public void Reservations_count_against_the_cap_until_released()
    {
        var (ledger, _) = Ledger(DemoApiFactory.NewStateDir(), new FakeTimeProvider(Noon));
        ledger.Restore(State(0.249m));

        var first = ledger.TryReserve(DailyCap.LimitUsd, DailyCap.ReservePerAnswerUsd);
        var second = ledger.TryReserve(DailyCap.LimitUsd, DailyCap.ReservePerAnswerUsd);
        var third = ledger.TryReserve(DailyCap.LimitUsd, DailyCap.ReservePerAnswerUsd);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(third);
        first.Release();
        first.Release();
        Assert.Equal(1, ledger.Reservations);
        Assert.NotNull(ledger.TryReserve(DailyCap.LimitUsd, DailyCap.ReservePerAnswerUsd));
    }

    private static (UsageLedger Ledger, RejectionCounter Rejections) Ledger(string dir, TimeProvider time)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StateDirectory.PathSetting] = dir,
        }).Build();
        // Never reached: nothing here is awake or flushed.
        var dataSource = Database.CreateDataSource("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=x;Timeout=1");
        var database = new DatabaseActivity(dataSource, config, time, NullLogger<DatabaseActivity>.Instance);
        var rejections = new RejectionCounter(time);
        return (new UsageLedger(StateDirectory.From(config), database, rejections, time, NullLogger<UsageLedger>.Instance), rejections);
    }

    private static async Task Finish(UsageLedger ledger, decimal cost)
    {
        var id = Guid.NewGuid();
        await ledger.StartAsync(new AnswerStarted(id, "dental-clinic", Noon, "keyword", "m", 8, true), CancellationToken.None);
        await ledger.FinishAsync(id, "dental-clinic", new AnswerFinished(
            Noon, AnswerStatus.Completed, new ChatUsage(100, 10, cost, CostSource.OpenRouter), "p", "g", false, false, 1, 0, 10, 20, null),
            CancellationToken.None);
    }

    private static DemoState State(decimal cost, params AnswerUsageRecord[] pending) => new(
        DemoState.CurrentFormat, DateOnly.FromDateTime(Noon.UtcDateTime), cost, new QuotaTotals(41200, 9120000),
        new Dictionary<string, int> { ["answer-limit"] = 3, ["busy"] = 1 }, pending, Noon.AddMinutes(-3));

    private static AnswerUsageRecord Row(decimal cost) => new(
        Guid.NewGuid(), "dental-clinic", Noon.AddSeconds(-5), "keyword", "mistralai/mistral-small-3.2-24b-instruct", 8, true,
        Noon, "completed", "DeepInfra", "gen-abc", 1200, 80, cost, "openrouter", false, false, 1, 0, 300, 600, null);
}
