using System.Net.Http.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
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
    public async Task Api_serves_as_a_role_that_is_not_the_owner()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        factory.CreateClient();

        var dataSource = factory.Services.GetRequiredService<NpgsqlDataSource>();
        await using var connection = await dataSource.OpenConnectionAsync();
        var (user, superuser) = await connection.QuerySingleAsync<(string User, bool Super)>(
            "select current_user, rolsuper from pg_roles where rolname = current_user");

        Assert.Equal("pastfix_api", user);
        Assert.False(superuser);
    }

    [Fact]
    public async Task Startup_refuses_a_superuser_or_owner_login()
    {
        await using var factory = new OwnerLoginFactory(allow: false);
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("row-level security", Messages(ex));
        Assert.Contains("ConnectionStrings:PastFixOwner", Messages(ex));
    }

    [Fact]
    public async Task Startup_allows_a_privileged_login_only_with_the_opt_in()
    {
        await using var factory = new OwnerLoginFactory(allow: true);
        await factory.InitializeAsync();

        using var response = await factory.CreateClient().GetAsync("/api/health");

        Assert.True(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Loading_at_startup_as_the_app_role_needs_the_owner_connection_string()
    {
        await using var factory = new NoOwnerFactory();
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("ConnectionStrings:PastFixOwner", Messages(ex));
        Assert.Contains(KnowledgeBaseStartup.LoadDataFolderSetting, Messages(ex));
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

    [Fact]
    public async Task Startup_cancels_usage_rows_left_started_for_over_ten_minutes_and_only_those()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var old = Guid.NewGuid();
        var recent = Guid.NewGuid();
        var done = Guid.NewGuid();
        await using (var dataSource = Database.CreateDataSource(factory.ConnectionString))
        {
            await UsageStore.StartAsync(dataSource, Start(old, now.AddMinutes(-11)));
            await UsageStore.StartAsync(dataSource, Start(recent, now.AddMinutes(-9)));
            await UsageStore.StartAsync(dataSource, Start(done, now.AddMinutes(-30)));
            await UsageStore.FinishAsync(dataSource, done, "dental-clinic", new AnswerUsageEnd(
                now.AddMinutes(-29), "failed", null, null, null, null, null, null, null, null, null, null, null, 5, "internal"));
        }

        factory.CreateClient();

        var rows = (await AnswerRequests.UsageRowsAsync(factory)).ToDictionary(r => r.Id);
        Assert.Equal("cancelled", rows[old].Status);
        Assert.NotNull(rows[old].CompletedAt);
        Assert.Equal("abandoned", rows[old].ErrorCode);
        Assert.Equal("started", rows[recent].Status);
        Assert.Null(rows[recent].CompletedAt);
        Assert.Equal("failed", rows[done].Status);
    }

    [Fact]
    public async Task Startup_with_no_abandoned_rows_still_succeeds()
    {
        await using var factory = new ApiFactory();
        await factory.InitializeAsync();

        using var response = await factory.CreateClient().GetAsync("/api/health");

        Assert.True(response.IsSuccessStatusCode);
    }

    private static AnswerUsageStart Start(Guid id, DateTimeOffset at) =>
        new(id, "dental-clinic", at, "keyword", "mistralai/mistral-small-3.2-24b-instruct", 8, true);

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
            await CreateDatabaseAsync(migrate: false);
    }

    private sealed class OwnerLoginFactory(bool allow) : ApiFactory
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            [KnowledgeBaseStartup.AllowPrivilegedLoginSetting] = allow ? "true" : "false"
        };

        public override async Task InitializeAsync()
        {
            await base.InitializeAsync();
            AppConnectionStringValue = ConnectionStringValue;
        }
    }

    private sealed class NoOwnerFactory : ApiFactory
    {
        protected override bool LoadDataFolderOnStartup => true;

        protected override string? OwnerConnectionStringForStartup => null;
    }

    private sealed class FixedDatabaseFactory : ApiFactory
    {
        public FixedDatabaseFactory(string connectionString) => ConnectionStringValue = connectionString;
    }
}
