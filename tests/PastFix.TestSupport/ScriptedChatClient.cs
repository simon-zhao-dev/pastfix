using Microsoft.Extensions.AI;

namespace PastFix.TestSupport;

/// <summary>One thing a <see cref="ScriptedChatClient"/> does, in order.</summary>
public abstract record ChatStep;

/// <summary>
/// A chat client that plays a script, so no test calls a real model. It yields the same update shapes as the
/// OpenRouter client (usage in a UsageContent, cost and provider in AdditionalProperties, a ResponseId), so the
/// gateway can't tell them apart. It keeps every message list it was given and whether its token was cancelled.
/// </summary>
public sealed class ScriptedChatClient(params ChatStep[] steps) : IChatClient
{
    public const string GenerationId = "gen-scripted";

    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

    /// <summary>True once the token passed to the client was cancelled while it was playing.</summary>
    public bool WasCancelled { get; private set; }

    /// <summary>Completes when the script reaches a <see cref="WaitForCancel"/> step.</summary>
    public Task Waiting => _waiting.Task;

    public static ChatStep Text(string text) => new TextStep(text);

    public static ChatStep Usage(int input, int output, decimal? cost) => new UsageStep(input, output, cost);

    public static ChatStep Fail(Exception exception) => new FailStep(exception);

    /// <summary>Moves a fake clock forward, so a test can give the first token and the total different times.</summary>
    public static ChatStep Delay(Microsoft.Extensions.Time.Testing.FakeTimeProvider time, TimeSpan by) => new DelayStep(time, by);

    public static ChatStep Finish(string reason) => new FinishStep(reason);

    public static ChatStep WaitForCancel() => new WaitStep();

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls.Add(messages.ToList());
        foreach (var step in steps)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                WasCancelled = true;
                cancellationToken.ThrowIfCancellationRequested();
            }

            switch (step)
            {
                case TextStep t:
                    yield return new ChatResponseUpdate(ChatRole.Assistant, t.Text) { ResponseId = GenerationId };
                    break;
                case UsageStep u:
                    var update = new ChatResponseUpdate { Role = ChatRole.Assistant, ResponseId = GenerationId, AdditionalProperties = [] };
                    update.Contents.Add(new UsageContent(new UsageDetails
                    {
                        InputTokenCount = u.Input,
                        OutputTokenCount = u.Output,
                        TotalTokenCount = u.Input + u.Output
                    }));
                    if (u.Cost is not null)
                    {
                        update.AdditionalProperties["cost"] = u.Cost.Value;
                    }

                    update.AdditionalProperties["provider"] = "DeepInfra";
                    yield return update;
                    break;
                case DelayStep d:
                    d.Time.Advance(d.By);
                    break;
                case FinishStep fin:
                    yield return new ChatResponseUpdate { Role = ChatRole.Assistant, ResponseId = GenerationId, FinishReason = new ChatFinishReason(fin.Reason) };
                    break;
                case FailStep f:
                    throw f.Exception;
                case WaitStep:
                    _waiting.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        WasCancelled = true;
                        throw;
                    }

                    break;
            }
        }
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private sealed record TextStep(string Text) : ChatStep;

    private sealed record UsageStep(int Input, int Output, decimal? Cost) : ChatStep;

    private sealed record DelayStep(Microsoft.Extensions.Time.Testing.FakeTimeProvider Time, TimeSpan By) : ChatStep;

    private sealed record FinishStep(string Reason) : ChatStep;

    private sealed record FailStep(Exception Exception) : ChatStep;

    private sealed record WaitStep : ChatStep;
}
