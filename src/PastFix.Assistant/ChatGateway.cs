using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace PastFix.Assistant;

/// <summary>Where a cost figure came from: OpenRouter's own, or tokens times the pinned prices.</summary>
public enum CostSource
{
    OpenRouter,
    Estimate
}

/// <summary>Tokens and cost of one answer. Every field is null when no usage arrived.</summary>
public sealed record ChatUsage(int? InputTokens, int? OutputTokens, decimal? CostUsd, CostSource? Source);

public abstract record GatewayUpdate;

public sealed record TextDelta(string Text) : GatewayUpdate;

/// <summary>
/// What is known about the call so far, sent whenever it changes (before the text that changed it). It lets a caller
/// record the generation ID, provider, first-token time and any usage of an answer that fails or is cancelled before
/// <see cref="Finished"/>. <paramref name="FirstToken"/> is null until text has arrived.
/// </summary>
public sealed record Progress(string? GenerationId, string? Provider, ChatUsage Usage, TimeSpan? FirstToken) : GatewayUpdate;

/// <summary>The end of a stream. <paramref name="FirstToken"/> is the total time when no text arrived.</summary>
public sealed record Finished(
    ChatUsage Usage,
    string? FinishReason,
    string? GenerationId,
    string? Provider,
    TimeSpan FirstToken,
    TimeSpan Total) : GatewayUpdate;

/// <summary>
/// The one way answers talk to the model: streams text, adds up usage, works out the cost and enforces the two
/// timeouts (to the first token, and for the whole answer). Timeouts end the model call and throw
/// <see cref="ChatTimeoutException"/>; the caller's own cancellation passes through unchanged.
/// </summary>
public sealed class ChatGateway(IChatClient client, ChatModel model, AnswerSettings settings, TimeProvider timeProvider)
{
    public async IAsyncEnumerable<GatewayUpdate> StreamAsync(
        IReadOnlyList<ChatMessage> messages, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var started = timeProvider.GetTimestamp();
        using var total = new CancellationTokenSource(settings.TotalTimeout, timeProvider);
        var first = new CancellationTokenSource(settings.FirstTokenTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, total.Token, first.Token);

        long? inputTokens = null, outputTokens = null;
        decimal? reportedCost = null;
        string? finishReason = null, generationId = null, provider = null;
        TimeSpan? firstToken = null;
        Progress? reported = null;

        try
        {
            await using var updates = client.GetStreamingResponseAsync(messages, null, linked.Token)
                .GetAsyncEnumerator(linked.Token);
            while (true)
            {
                try
                {
                    if (!await updates.MoveNextAsync())
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
                    && (total.IsCancellationRequested || first.IsCancellationRequested))
                {
                    // Only our own timers count as a timeout; any other cancellation propagates as it is.
                    throw total.IsCancellationRequested
                        ? new ChatTimeoutException($"The answer took longer than {settings.TotalTimeout.TotalSeconds:0.#} seconds.")
                        : new ChatTimeoutException($"The model sent nothing within {settings.FirstTokenTimeout.TotalSeconds:0.#} seconds.");
                }

                var update = updates.Current;
                generationId ??= update.ResponseId;
                if (update.FinishReason is { } reason)
                {
                    finishReason = reason.Value;
                }

                if (update.AdditionalProperties is { } extra)
                {
                    if (extra.TryGetValue("cost", out var cost) && cost is not null)
                    {
                        reportedCost = (reportedCost ?? 0) + Convert.ToDecimal(cost);
                    }

                    if (extra.TryGetValue("provider", out var host) && host is string name)
                    {
                        provider = name;
                    }
                }

                foreach (var content in update.Contents)
                {
                    if (content is UsageContent usage)
                    {
                        inputTokens = Add(inputTokens, usage.Details.InputTokenCount);
                        outputTokens = Add(outputTokens, usage.Details.OutputTokenCount);
                    }
                }

                var text = string.Concat(update.Contents.OfType<TextContent>().Select(t => t.Text));
                if (text.Length > 0 && firstToken is null)
                {
                    firstToken = timeProvider.GetElapsedTime(started);
                    first.Dispose(); // the first-token timer has done its job
                }

                var progress = new Progress(generationId, provider, Usage(inputTokens, outputTokens, reportedCost), firstToken);
                if (progress != reported)
                {
                    reported = progress;
                    yield return progress;
                }

                if (text.Length > 0)
                {
                    yield return new TextDelta(text);
                }
            }
        }
        finally
        {
            first.Dispose();
        }

        var elapsed = timeProvider.GetElapsedTime(started);
        yield return new Finished(
            Usage(inputTokens, outputTokens, reportedCost), finishReason, generationId, provider, firstToken ?? elapsed, elapsed);
    }

    private ChatUsage Usage(long? input, long? output, decimal? reportedCost)
    {
        var inTokens = input is null ? (int?)null : checked((int)input.Value);
        var outTokens = output is null ? (int?)null : checked((int)output.Value);
        if (reportedCost is not null)
        {
            return new ChatUsage(inTokens, outTokens, reportedCost, CostSource.OpenRouter);
        }

        if (inTokens is null && outTokens is null)
        {
            return new ChatUsage(null, null, null, null);
        }

        var estimate = ((inTokens ?? 0) * model.InputPricePerMillion + (outTokens ?? 0) * model.OutputPricePerMillion) / 1_000_000m;
        return new ChatUsage(inTokens, outTokens, estimate, CostSource.Estimate);
    }

    private static long? Add(long? sum, long? value) => value is null ? sum : (sum ?? 0) + value;
}
