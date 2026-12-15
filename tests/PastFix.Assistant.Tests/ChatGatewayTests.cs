using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using PastFix.Assistant;

namespace PastFix.Assistant.Tests;

public sealed class ChatGatewayTests
{
    private static readonly IReadOnlyList<ChatMessage> Messages = [new(ChatRole.User, "How do I reset the VPN?")];

    private static ChatGateway Gateway(ScriptedChatClient client, FakeTimeProvider? time = null) =>
        new(client, ChatModels.MistralSmall32, AnswerSettings.Preregistered, time ?? new FakeTimeProvider());

    private static async Task<List<GatewayUpdate>> Collect(ChatGateway gateway, CancellationToken ct = default)
    {
        var updates = new List<GatewayUpdate>();
        await foreach (var update in gateway.StreamAsync(Messages, ct))
        {
            updates.Add(update);
        }

        return updates;
    }

    [Fact]
    public async Task Text_streams_through_and_the_reported_cost_is_used()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Text("Restart "), ScriptedChatClient.Text("it."), ScriptedChatClient.Usage(2500, 250, 0.0003m));

        var updates = await Collect(Gateway(client));

        Assert.Equal(["Restart ", "it."], updates.OfType<TextDelta>().Select(t => t.Text));
        var finished = Assert.IsType<Finished>(updates[^1]);
        Assert.Equal(new ChatUsage(2500, 250, 0.0003m, CostSource.OpenRouter), finished.Usage);
        Assert.Equal(ScriptedChatClient.GenerationId, finished.GenerationId);
        Assert.Equal("DeepInfra", finished.Provider);
        Assert.Equal(Messages, Assert.Single(client.Calls));
    }

    [Fact]
    public async Task Progress_reports_the_generation_id_and_first_token_before_a_failure()
    {
        var time = new FakeTimeProvider();
        var client = new ScriptedChatClient(
            ScriptedChatClient.Delay(time, TimeSpan.FromMilliseconds(300)), ScriptedChatClient.Text("Restart "),
            ScriptedChatClient.Text("the "), ScriptedChatClient.Fail(new ChatModelException("dropped")));
        var updates = new List<GatewayUpdate>();

        await Assert.ThrowsAsync<ChatModelException>(async () =>
        {
            await foreach (var update in Gateway(client, time).StreamAsync(Messages))
            {
                updates.Add(update);
            }
        });

        // Sent once, before the text that made it known; unchanged state is not repeated.
        Assert.IsType<Progress>(updates[0]);
        Assert.Equal(new Progress(ScriptedChatClient.GenerationId, null, new ChatUsage(null, null, null, null), TimeSpan.FromMilliseconds(300)), updates[0]);
        Assert.Equal(["Restart ", "the "], updates.OfType<TextDelta>().Select(t => t.Text));
        Assert.Single(updates.OfType<Progress>());
    }

    [Fact]
    public async Task Without_a_reported_cost_it_is_estimated_from_the_pinned_prices()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("x"), ScriptedChatClient.Usage(2500, 250, null));

        var finished = Assert.IsType<Finished>((await Collect(Gateway(client)))[^1]);

        // 2500 * 0.075 / 1M + 250 * 0.20 / 1M
        Assert.Equal(new ChatUsage(2500, 250, 0.0002375m, CostSource.Estimate), finished.Usage);
    }

    [Fact]
    public async Task Without_usage_everything_is_null()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("x"));

        var finished = Assert.IsType<Finished>((await Collect(Gateway(client)))[^1]);

        Assert.Equal(new ChatUsage(null, null, null, null), finished.Usage);
    }

    [Fact]
    public async Task Usage_reported_in_pieces_is_summed_once()
    {
        var client = new ScriptedChatClient(
            ScriptedChatClient.Text("x"), ScriptedChatClient.Usage(100, 0, 0.0001m), ScriptedChatClient.Usage(0, 50, 0.0002m));

        var finished = Assert.IsType<Finished>((await Collect(Gateway(client)))[^1]);

        Assert.Equal(new ChatUsage(100, 50, 0.0003m, CostSource.OpenRouter), finished.Usage);
    }

    [Fact]
    public async Task Times_come_from_the_time_provider()
    {
        var time = new FakeTimeProvider();
        var client = new ScriptedChatClient(
            ScriptedChatClient.Delay(time, TimeSpan.FromSeconds(2)),
            ScriptedChatClient.Text("x"),
            ScriptedChatClient.Delay(time, TimeSpan.FromSeconds(3)));

        var finished = Assert.IsType<Finished>((await Collect(Gateway(client, time)))[^1]);

        Assert.Equal(TimeSpan.FromSeconds(2), finished.FirstToken);
        Assert.Equal(TimeSpan.FromSeconds(5), finished.Total);
    }

    [Fact]
    public async Task No_first_token_in_twenty_seconds_is_a_timeout_and_the_call_is_cancelled()
    {
        var time = new FakeTimeProvider();
        var client = new ScriptedChatClient(ScriptedChatClient.WaitForCancel());
        var task = Collect(Gateway(client, time));
        await client.Waiting;

        time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<ChatTimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("20", ex.Message);
        Assert.True(client.WasCancelled);
    }

    [Fact]
    public async Task A_slow_answer_is_cut_off_at_sixty_seconds_even_after_the_first_token()
    {
        var time = new FakeTimeProvider();
        var client = new ScriptedChatClient(ScriptedChatClient.Text("Restart "), ScriptedChatClient.WaitForCancel());
        var received = new List<string>();
        var task = Task.Run(async () =>
        {
            await foreach (var update in Gateway(client, time).StreamAsync(Messages))
            {
                if (update is TextDelta t)
                {
                    received.Add(t.Text);
                }
            }
        });
        await client.Waiting;

        time.Advance(TimeSpan.FromSeconds(59)); // well past the 20 s first-token limit: that one is done
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<ChatTimeoutException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("60", ex.Message);
        Assert.Equal(["Restart "], received);
        Assert.True(client.WasCancelled);
    }

    [Fact]
    public async Task The_callers_cancellation_passes_through_unchanged()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("Restart "), ScriptedChatClient.WaitForCancel());
        using var cts = new CancellationTokenSource();
        var task = Task.Run(async () =>
        {
            await foreach (var _ in Gateway(client).StreamAsync(Messages, cts.Token))
            {
            }
        });
        await client.Waiting;

        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(client.WasCancelled);
    }

    [Fact]
    public async Task A_cancellation_that_is_not_ours_is_not_reported_as_a_timeout()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Fail(new TaskCanceledException("client gave up")));

        await Assert.ThrowsAsync<TaskCanceledException>(() => Collect(Gateway(client)));
    }

    [Fact]
    public async Task The_finish_reason_is_reported()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("x"), ScriptedChatClient.Finish("length"));

        Assert.Equal("length", Assert.IsType<Finished>((await Collect(Gateway(client)))[^1]).FinishReason);
    }

    [Fact]
    public async Task Model_errors_pass_through()
    {
        var client = new ScriptedChatClient(ScriptedChatClient.Text("a"), ScriptedChatClient.Fail(new ChatModelException("boom")));

        await Assert.ThrowsAsync<ChatModelException>(() => Collect(Gateway(client)));
    }
}
