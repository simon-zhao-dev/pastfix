using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PastFix.Api;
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
/// OpenRouter key and send text to it.
/// </remarks>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    /// <summary>The model hybrid tests use: the default, picked by the rule in task 6b.</summary>
    public static readonly MeasuredModel HybridModel = EmbeddingModels.Qwen3Embedding8B;

    public string ConnectionString => ConnectionStringValue;

    protected string ConnectionStringValue { get; set; } = "";

    /// <summary>Whether the API loads data/ into the database itself at startup, as in Development.</summary>
    protected virtual bool LoadDataFolderOnStartup => false;

    /// <summary>Extra settings, applied last.</summary>
    protected virtual IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>();

    /// <summary>Replaces the query embedder, or null to keep the real one.</summary>
    protected virtual IQueryEmbedder? QueryEmbedder => null;

    /// <summary>Hybrid search over the stored question vectors, so only golden questions can be searched.</summary>
    public static ApiFactory Hybrid() => new HybridApiFactory();

    public virtual async Task InitializeAsync()
    {
        ConnectionStringValue = await PostgresDatabase.CreateConnectionStringAsync();
        await using var dataSource = Database.CreateDataSource(ConnectionStringValue);
        await DataLoader.ReplaceAllAsync(dataSource, DataLoader.ReadDataFolder(DataFolder.Resolve(null)));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting($"ConnectionStrings:{Database.ConnectionStringName}", ConnectionString);
        builder.UseSetting(KnowledgeBaseStartup.LoadDataFolderSetting, LoadDataFolderOnStartup ? "true" : "false");
        builder.UseSetting("DataPath", DataFolder.Resolve(null));
        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        if (QueryEmbedder is { } embedder)
        {
            builder.ConfigureTestServices(services => services.AddSingleton(embedder));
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
        new CachedQueryEmbedder(QuestionFiles.All.Select(path => QuestionFiles.LoadEmbeddings(path, HybridModel)).ToList());
}
