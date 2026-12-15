using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PastFix.Api;
using PastFix.Api.Tests;
using PastFix.Assistant;
using PastFix.TestSupport;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.E2EHost;

/// <summary>
/// The API test factory with answers turned on and a chat model that answers every question from a script, so the
/// end-to-end test never reaches OpenRouter.
/// </summary>
public sealed class E2EApiFactory : ApiFactory
{
    protected override void ReplaceServices(IServiceCollection services)
    {
        services.RemoveAll<IChatClient>();
        services.AddSingleton<IChatClient>(new E2EChatClient());
        // Stands in for "a chat model and a key are configured", without a key, as ApiFactory does for ScriptedChat.
        services.RemoveAll<AnswerAvailability>();
        services.AddSingleton(AnswerAvailability.EnabledWith(ChatModels.MistralSmall32));
    }
}

/// <summary>
/// Plays a new <see cref="ScriptedChatClient"/> per call, because one plays a single script. The script is chosen by
/// the question, not by call order, so a page reload or a retried test gets the same answers.
/// </summary>
public sealed class E2EChatClient : IChatClient
{
    /// <summary>The golden question whose expected ticket is DC-1042, so keyword search sends DC-1042 to the model.</summary>
    public const string CitedQuestion =
        "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.";

    private const string QuestionTag = "<question>\n";

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        return ScriptFor(Question(list)).GetStreamingResponseAsync(list, options, cancellationToken);
    }

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        return ScriptFor(Question(list)).GetResponseAsync(list, options, cancellationToken);
    }

    /// <summary>
    /// The cited question gets a complete answer that cites DC-1042; any other question streams a little text and
    /// then waits until the user presses Stop.
    /// </summary>
    private static ScriptedChatClient ScriptFor(string question) => question == CitedQuestion
        ? new ScriptedChatClient(
            Text("Rebuild the Outlook profile and re-enable cached mode, then re-add the shared mailbox "),
            Text("[DC-1042]."),
            Usage(1200, 24, 0.0001m),
            Finish("stop"))
        : new ScriptedChatClient(Text("Checking the past tickets for this "), WaitForCancel());

    /// <summary>The question from the user message AnswerPrompt builds: the text inside its question tag.</summary>
    private static string Question(IReadOnlyList<ChatMessage> messages)
    {
        var user = messages.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var start = user.LastIndexOf(QuestionTag, StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }

        var question = user[(start + QuestionTag.Length)..];
        var end = question.LastIndexOf("\n</question>", StringComparison.Ordinal);
        return end < 0 ? question : question[..end];
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
