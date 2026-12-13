using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using PastFix.Api;
using PastFix.Core;
using PastFix.Storage;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>
/// Starts the API in memory against its own Postgres database, loaded with the repo's demo data the way the load
/// command does it. The API reads it at startup as it does in production.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public string ConnectionString => ConnectionStringValue;

    protected string ConnectionStringValue { get; set; } = "";

    /// <summary>Whether the API loads data/ into the database itself at startup, as in Development.</summary>
    protected virtual bool LoadDataFolderOnStartup => false;

    public virtual async Task InitializeAsync()
    {
        ConnectionStringValue = await PostgresDatabase.CreateConnectionStringAsync();
        await using var dataSource = Database.CreateDataSource(ConnectionString);
        await DataLoader.ReplaceAllAsync(dataSource, DataLoader.ReadDataFolder(DataFolder.Resolve(null)));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting($"ConnectionStrings:{Database.ConnectionStringName}", ConnectionString);
        builder.UseSetting(KnowledgeBaseStartup.LoadDataFolderSetting, LoadDataFolderOnStartup ? "true" : "false");
        builder.UseSetting("DataPath", DataFolder.Resolve(null));
    }

    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
}
