using System.Net.Http.Json;
using PastFix.Core;
using PastFix.Storage;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>Where the API gets its data at startup, and what it says when it can't.</summary>
public class StartupTests
{
    [Fact]
    public async Task Startup_loads_the_data_folder_into_an_empty_database()
    {
        // No tables at all, as on a fresh docker compose database.
        await using var factory = new EmptyDatabaseFactory(loadDataFolder: true);
        await factory.InitializeAsync();

        var clients = await factory.CreateClient().GetFromJsonAsync<List<ClientInfo>>("/api/clients");

        Assert.Equal(
            new[] { "accounting-firm", "construction-company", "dental-clinic", "law-office", "vet-clinic" },
            clients!.Select(c => c.Id));
    }

    [Fact]
    public async Task An_empty_database_without_loading_stops_startup_naming_the_load_command()
    {
        await using var factory = new EmptyDatabaseFactory(loadDataFolder: false);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(Database.LoadCommand, Messages(ex));
    }

    [Fact]
    public async Task An_unreachable_database_stops_startup_naming_docker_compose()
    {
        // Port 1 on this machine: nothing listens there, so the connection is refused at once.
        await using var factory = new FixedDatabaseFactory("Host=127.0.0.1;Port=1;Database=pastfix;Username=pastfix;Password=x;Timeout=3");

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("docker compose up -d", Messages(ex));
        Assert.DoesNotContain("Password", Messages(ex));
    }

    private static string Messages(Exception ex) =>
        string.Join(" | ", Enumerable.Repeat(ex, 1).Concat(Inner(ex)).Select(e => e.Message));

    private static IEnumerable<Exception> Inner(Exception ex)
    {
        for (var e = ex.InnerException; e is not null; e = e.InnerException)
        {
            yield return e;
        }
    }

    private sealed class EmptyDatabaseFactory(bool loadDataFolder) : ApiFactory
    {
        protected override bool LoadDataFolderOnStartup => loadDataFolder;

        public override async Task InitializeAsync() =>
            ConnectionStringValue = await PostgresDatabase.CreateConnectionStringAsync(migrate: false);
    }

    private sealed class FixedDatabaseFactory : ApiFactory
    {
        public FixedDatabaseFactory(string connectionString) => ConnectionStringValue = connectionString;
    }
}
