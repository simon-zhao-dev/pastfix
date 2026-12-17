using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PastFix.Api;
using PastFix.Assistant;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Storage;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>
/// Starts the API in memory against its own Postgres database, loaded with the repo's demo data the way the load
/// command does it. The API reads it at startup as it does in production.
/// </summary>
/// <remarks>
/// The environment is "Testing", not Development, so user-secrets are never loaded: a test can't pick up a real
/// OpenRouter key and send text to it. The chat client is always replaced, so the real OpenRouter one is never built:
/// by <see cref="ScriptedChat"/> (which also turns answers on), or else by one that fails every call.
/// </remarks>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>The model hybrid tests use: the default, picked by the rule in task 6b.</summary>
    public static readonly MeasuredModel HybridModel = EmbeddingModels.Qwen3Embedding8B;

    /// <summary>The owner's connection string: for tests that read or change the database directly, outside the API.</summary>
    public string ConnectionString => ConnectionStringValue;

    protected string ConnectionStringValue { get; set; } = "";

    /// <summary>The API's own connection string (login pastfix_api, under row-level security). Defaults to the owner's.</summary>
    protected string? AppConnectionStringValue { get; set; }

    /// <summary>What the API gets as ConnectionStrings:PastFixOwner: only needed when it loads the data folder itself.</summary>
    protected virtual string? OwnerConnectionStringForStartup => LoadDataFolderOnStartup ? ConnectionStringValue : null;

    /// <summary>Whether the API loads data/ into the database itself at startup, as in Development.</summary>
    protected virtual bool LoadDataFolderOnStartup => false;

    /// <summary>Extra settings, applied last.</summary>
    protected virtual IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>();

    /// <summary>Replaces the query embedder, or null to keep the real one.</summary>
    protected virtual IQueryEmbedder? QueryEmbedder => null;

    /// <summary>The chat model answers talk to. Set it before the first request; answers are off without it.</summary>
    public ScriptedChatClient? ScriptedChat { get; init; }

    /// <summary>The clock answers use (timeouts and timings), or null for the real one.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Last-minute replacements of the app's services, for one test's needs.</summary>
    protected virtual void ReplaceServices(IServiceCollection services)
    {
    }

    /// <summary>Hybrid search over the stored question vectors, so only golden questions can be searched.</summary>
    public static ApiFactory Hybrid() => new HybridApiFactory();

    public virtual async Task InitializeAsync()
    {
        await CreateDatabaseAsync();
        await using var dataSource = Database.CreateDataSource(ConnectionStringValue);
        await DataLoader.ReplaceAllAsync(dataSource, DataLoader.ReadDataFolder(DataFolder.Resolve(null)));
    }

    /// <summary>A new database: the owner string for the test, and the app login's for the API.</summary>
    protected async Task CreateDatabaseAsync(bool migrate = true)
    {
        var logins = await PostgresDatabase.CreateLoginsAsync(migrate);
        ConnectionStringValue = logins.Owner;
        AppConnectionStringValue = logins.App;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting($"ConnectionStrings:{Database.ConnectionStringName}", AppConnectionStringValue ?? ConnectionStringValue);
        if (OwnerConnectionStringForStartup is { } owner)
        {
            builder.UseSetting($"ConnectionStrings:{Database.OwnerConnectionStringName}", owner);
        }

        builder.UseSetting(KnowledgeBaseStartup.LoadDataFolderSetting, LoadDataFolderOnStartup ? "true" : "false");
        builder.UseSetting("DataPath", DataFolder.Resolve(null));
        // Roomy defaults, so a test that sends many requests isn't limited by accident; tests of the limits set their own.
        foreach (var (key, value) in new Dictionary<string, string> {
            ["Limits:AnswersPerHour"] = "1000", ["Limits:ConcurrentAnswers"] = "100", ["Limits:HybridPerHour"] = "100000",
            ["Limits:RequestsPerMinute"] = "100000", ["Limits:RequestsPerHour"] = "1000000" })
        {
            builder.UseSetting(key, value);
        }

        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        if (QueryEmbedder is { } embedder)
        {
            builder.ConfigureTestServices(services => services.AddSingleton(embedder));
        }

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IChatClient>();
            services.AddSingleton<IChatClient>(ScriptedChat ?? (IChatClient)new NoChatClient());
            if (ScriptedChat is not null)
            {
                // Stands in for "a chat model and a key are configured", without a key.
                services.RemoveAll<AnswerAvailability>();
                services.AddSingleton(AnswerAvailability.EnabledWith(ChatModels.MistralSmall32));
            }

            if (Time is { } time)
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(time);
            }

            ReplaceServices(services);
        });
    }

    /// <summary>Takes the real chat client's place when a test gives no script; nothing may call it.</summary>
    private sealed class NoChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This test has no ScriptedChat, so nothing may call a chat model.");

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("This test has no ScriptedChat, so nothing may call a chat model.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
}

/// <summary>Hybrid mode with the default model's stored question vectors.</summary>
public class HybridApiFactory : ApiFactory
{
    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["Search:Mode"] = "hybrid",
        ["OpenRouter:EmbeddingModel"] = HybridModel.Slug
    };

    protected override IQueryEmbedder? QueryEmbedder =>
        new StoredQueryEmbedder(QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, HybridModel)).ToList());
}
