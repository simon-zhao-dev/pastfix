using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PastFix.Api;
using PastFix.Core;
using PastFix.Storage;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>
/// "Don't wake Neon" (plan 3.5): startup from the snapshot and the state file, health and search in memory, degraded
/// mode, the weekly touch, and what happens when the database can't be reached.
/// </summary>
public class QuietDatabaseTests
{
    // Nothing listens on port 1, so any attempt to reach the database fails at once: a database that can't be woken.
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=pastfix;Username=pastfix_api;Password=x;Timeout=3";

    private const string OutlookQuestion = "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.";

    [Fact]
    public async Task Startup_with_a_matching_snapshot_does_not_touch_the_database()
    {
        var (dir, logins, loadId) = await PrimedAsync();
        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        await ReadEverythingAsync(http);

        Assert.Equal(0, factory.Connections);
    }

    [Fact]
    public async Task Health_never_touches_the_database()
    {
        var (dir, logins, loadId) = await PrimedAsync();
        await CheckedAsync(dir, Unreachable);
        await using var factory = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, LoadId = loadId, AppConnectionString = Unreachable, ScriptedChat = new ScriptedChatClient()
        };
        await factory.InitializeAsync();

        for (var i = 0; i < 3; i++)
        {
            var health = await factory.CreateClient().GetFromJsonAsync<HealthResponse>("/api/health");
            Assert.Equal(("ok", 5, true, null, null), (health!.Status, health.Clients, health.Answers, health.PausedUntil, health.PauseReason));
        }
    }

    [Fact]
    public async Task Search_never_touches_the_database()
    {
        var (dir, logins, loadId) = await PrimedAsync();
        await CheckedAsync(dir, Unreachable);
        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, AppConnectionString = Unreachable };
        await factory.InitializeAsync();

        await ReadEverythingAsync(factory.CreateClient());
    }

    [Fact]
    public async Task Startup_after_a_new_load_id_reads_the_database_under_rls_and_writes_the_snapshot()
    {
        var dir = DemoApiFactory.NewStateDir();
        await using var factory = new DemoApiFactory { StateDir = dir };
        await factory.InitializeAsync();
        var loadId = await factory.DatabaseLoadIdAsync();
        await using var started = new DemoApiFactory { StateDir = dir, Logins = factory.DatabaseLogins, LoadId = loadId };
        await started.InitializeAsync();

        var clients = await started.CreateClient().GetFromJsonAsync<List<ClientInfo>>("/api/clients");

        Assert.Equal(5, clients!.Count);
        Assert.True(started.Connections > 0);
        // The API's login is the app role, so row-level security applied: each client's rows were read under its own ID.
        Assert.Equal(PostgresDatabase.AppLogin, new NpgsqlConnectionStringBuilder(factory.DatabaseLogins.App).Username);
        var snapshot = KnowledgeSnapshot.TryRead(Path.Combine(dir, KnowledgeSnapshot.FileName(loadId)), loadId);
        Assert.NotNull(snapshot);
        Assert.All(snapshot, c => Assert.NotEmpty(c.Tickets));
        Assert.Equal(Serialize(await started.DatabaseRowsAsync()), Serialize(snapshot));
    }

    [Fact]
    public async Task Corrupt_snapshot_is_ignored_and_rebuilt()
    {
        var (dir, logins, loadId) = await PrimedAsync();
        var path = Path.Combine(dir, KnowledgeSnapshot.FileName(loadId));
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[bytes.Length / 2] ^= 0x20;
        await File.WriteAllBytesAsync(path, bytes);
        Assert.Null(KnowledgeSnapshot.TryRead(path, loadId));

        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId };
        await factory.InitializeAsync();
        await ReadEverythingAsync(factory.CreateClient());

        Assert.True(factory.Connections > 0);
        Assert.NotNull(KnowledgeSnapshot.TryRead(path, loadId));
    }

    [Fact]
    public async Task Both_copies_bad_seeds_from_the_database()
    {
        var dir = DemoApiFactory.NewStateDir();
        await File.WriteAllTextAsync(Path.Combine(dir, StateFile.FileName), "{\"format\":1,\"day\":");
        await File.WriteAllTextAsync(Path.Combine(dir, StateFile.FileName + ".prev"), "not json");
        await using var prime = new DemoApiFactory { StateDir = DemoApiFactory.NewStateDir() };
        await prime.InitializeAsync();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        await using (var owner = Database.CreateDataSource(prime.DatabaseLogins.Owner))
        {
            var row = new AnswerUsageRecord(Guid.NewGuid(), "dental-clinic", now, "keyword", "m", 8, true, now, "completed",
                null, null, 1000, 50, 0.1m, "openrouter", false, false, 1, 0, 300, 600, null);
            await UsageStore.FlushAsync(owner, new UsageFlush([row], [new QuotaDay(today, 4000, 90000)], []));
        }

        await using var factory = new DemoApiFactory { StateDir = dir, Logins = prime.DatabaseLogins };
        await factory.InitializeAsync();
        factory.CreateClient();

        Assert.Equal(0.1m, factory.Ledger.SpentToday);
        Assert.Equal(new QuotaTotals(4000, 90000), factory.Ledger.Quota);
        // Written again at once, so the next start needs no database.
        Assert.Equal(0.1m, (await StateFile.ReadAsync(dir))!.ModelCostUsd);
    }

    [Fact]
    public async Task Old_schema_setting_starts_in_degraded_mode()
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        var dir = DemoApiFactory.NewStateDir();
        await using var factory = new DemoApiFactory { StateDir = dir, SchemaVersion = SchemaMigrator.Scripts[^1].Version - 1, ScriptedChat = chat };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");
        var search = await http.GetAsync("/api/clients/dental-clinic/tickets/search?q=outlook");
        var answer = await PostAsync(http, "dental-clinic", OutlookQuestion);

        Assert.Equal((false, null, PauseReasons.UpdatePending), (health!.Answers, health.PausedUntil, health.PauseReason));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Equal("urn:pastfix:problem:update-pending", await ProblemType(answer));
        Assert.Empty(chat.Calls);
        // Degraded mode leaves the state file alone, so the next full start finds it as it was.
        Assert.False(File.Exists(Path.Combine(dir, StateFile.FileName)));
    }

    [Fact]
    public async Task Weekly_touch_runs_once_after_7_days()
    {
        var (dir, logins, loadId) = await PrimedAsync();
        var state = (await StateFile.ReadAsync(dir))!;
        await StateFile.WriteAsync(dir, state with { LastDatabaseTouch = DateTimeOffset.UtcNow.AddDays(-8) });

        await using (var first = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId })
        {
            await first.InitializeAsync();
            first.CreateClient();
            Assert.Equal(1, first.Connections);
        }

        Assert.True((await StateFile.ReadAsync(dir))!.LastDatabaseTouch > DateTimeOffset.UtcNow.AddMinutes(-5));
        await using var second = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId };
        await second.InitializeAsync();
        second.CreateClient();
        Assert.Equal(0, second.Connections);
    }

    [Fact]
    public async Task Unreachable_database_with_a_snapshot_pauses_answers_only()
    {
        // A snapshot from an earlier start, but no state file: today's spend can't be known, so answers wait.
        var (dir, logins, _) = await PrimedAsync();
        File.Delete(Path.Combine(dir, StateFile.FileName));
        File.Delete(Path.Combine(dir, StateFile.FileName + ".prev"));
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, AppConnectionString = Unreachable, ScriptedChat = chat };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");
        var answer = await PostAsync(http, "dental-clinic", OutlookQuestion);

        Assert.Equal((false, null, PauseReasons.DatabasePaused), (health!.Answers, health.PausedUntil, health.PauseReason));
        Assert.Equal("urn:pastfix:problem:database-paused", await ProblemType(answer));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Empty(chat.Calls);
        await ReadEverythingAsync(http);
        Assert.False(File.Exists(Path.Combine(dir, StateFile.FileName)));
    }

    [Fact]
    public async Task Database_refusing_with_a_limit_error_falls_back_to_the_snapshot()
    {
        // Neon answers a suspended or over-quota compute with a server error (a PostgresException), not a refused socket.
        // A login with a connection limit of 0 gets one from real Postgres: 53300, too_many_connections.
        var (dir, logins, _) = await PrimedAsync();
        File.Delete(Path.Combine(dir, StateFile.FileName));
        File.Delete(Path.Combine(dir, StateFile.FileName + ".prev"));
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, AppConnectionString = await LimitedLoginAsync(logins), ScriptedChat = chat
        };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");
        var answer = await PostAsync(http, "dental-clinic", OutlookQuestion);

        Assert.Equal((false, PauseReasons.DatabasePaused), (health!.Answers, health.PauseReason));
        Assert.Equal("urn:pastfix:problem:database-paused", await ProblemType(answer));
        Assert.Empty(chat.Calls);
        await ReadEverythingAsync(http);
        // The server refused: it was not counted as a touch or a wake.
        var database = factory.Services.GetRequiredService<DatabaseActivity>();
        Assert.Equal((0, null), (database.Wakes, database.LastTouch));
    }

    [Fact]
    public async Task Login_check_refused_with_a_limit_error_pauses_answers_instead_of_stopping()
    {
        // A snapshot start whose login isn't recorded as checked: the check meets Neon's limit error.
        var (dir, logins, loadId) = await PrimedAsync();
        var chat = new ScriptedChatClient(Text("never sent"));
        await using var factory = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, LoadId = loadId, AppConnectionString = await LimitedLoginAsync(logins), ScriptedChat = chat
        };
        await factory.InitializeAsync();
        var http = factory.CreateClient();

        var health = await http.GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.Equal((false, PauseReasons.DatabasePaused), (health!.Answers, health.PauseReason));
        await ReadEverythingAsync(http);
    }

    [Fact]
    public async Task Database_that_does_not_exist_stays_fatal_even_with_a_snapshot()
    {
        // 3D000 is a setup mistake, not Neon resting: startup stops instead of serving a snapshot forever.
        var (dir, logins, _) = await PrimedAsync();
        var missing = new NpgsqlConnectionStringBuilder(logins.App) { Database = "pastfix_missing" }.ConnectionString;
        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, AppConnectionString = missing };
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("pastfix_missing", Messages(ex));
    }

    // A login the server refuses with 53300 at every connection (it never gets far enough to need a grant).
    private static async Task<string> LimitedLoginAsync(DatabaseLogins logins)
    {
        var name = $"limited_{Guid.NewGuid():N}"[..20];
        await using (var owner = new NpgsqlConnection(logins.Owner))
        {
            await owner.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"create role {name} login password 'limited' connection limit 0", owner);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(logins.App) { Username = name, Password = "limited", Pooling = false }.ConnectionString;
    }

    [Fact]
    public async Task Privileged_login_on_a_snapshot_start_is_refused_at_startup()
    {
        // The state file is from a run as the app login; then the owner's string is pasted into ConnectionStrings:PastFix.
        var (dir, logins, loadId) = await PrimedAsync();
        await using var factory = new DemoApiFactory { StateDir = dir, Logins = logins, LoadId = loadId, AppConnectionString = logins.Owner };
        await factory.InitializeAsync();

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("row-level security", Messages(ex));
        Assert.Equal(1, factory.Connections);
    }

    [Fact]
    public async Task Privileged_login_found_at_flush_stops_the_app()
    {
        // The startup check is bypassed by a state file that claims the owner's login passed it.
        var (dir, logins, loadId) = await PrimedAsync();
        await CheckedAsync(dir, logins.Owner);
        // Tomorrow, so the primed run's touch (at the real time) is in the past and the database counts as asleep: the
        // answer's row waits for the flush instead of being written through. With today's noon, a run after 12:04 UTC
        // saw a touch in the future, wrote through, and stopped the app before the flush below.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(UsageLedgerTests.Noon().AddDays(1));
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 10, 0.0001m), Finish("stop"));
        await using var factory = new DemoApiFactory
        {
            StateDir = dir, Logins = logins, LoadId = loadId, AppConnectionString = logins.Owner, ScriptedChat = chat, Time = time
        };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        Assert.Equal(0, factory.Connections);
        time.Advance(TimeSpan.FromMinutes(10));
        await AnswerAsync(http, "dental-clinic", OutlookQuestion);
        var lifetime = factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();

        await Assert.ThrowsAsync<PrivilegedLoginException>(() => factory.Ledger.FlushAsync());

        Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
        var connections = factory.Connections;
        time.Advance(UsageFlusher.FlushEvery * 3);
        await Task.Delay(200);
        Assert.Equal(connections, factory.Connections);
        Assert.Empty(await UsageRowsAsync(factory));
    }

    // The state file records this login as checked when the database was last up, as it would after a run with it.
    private static async Task CheckedAsync(string dir, string connectionString)
    {
        var state = (await StateFile.ReadAsync(dir))!;
        await StateFile.WriteAsync(dir, state with { CheckedLogin = DatabaseActivity.Fingerprint(connectionString) });
    }

    private static string Messages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            messages.Add(e.Message);
        }

        return string.Join(" | ", messages);
    }

    // A first start without PASTFIX_LOAD_ID: it reads the database and leaves a snapshot and a state file behind.
    private static async Task<(string Dir, DatabaseLogins Logins, Guid LoadId)> PrimedAsync()
    {
        var dir = DemoApiFactory.NewStateDir();
        await using var factory = new DemoApiFactory { StateDir = dir };
        await factory.InitializeAsync();
        factory.CreateClient();
        var loadId = await factory.DatabaseLoadIdAsync();
        Assert.True(File.Exists(Path.Combine(dir, KnowledgeSnapshot.FileName(loadId))));
        Assert.NotNull(await StateFile.ReadAsync(dir));
        return (dir, factory.DatabaseLogins, loadId);
    }

    // Every read route: the client list, both searches and both lookups.
    private static async Task ReadEverythingAsync(HttpClient http)
    {
        foreach (var url in new[]
                 {
                     "/api/health", "/api/clients", "/api/clients/dental-clinic/tickets/search?q=outlook",
                     "/api/clients/dental-clinic/runbooks/search?q=printer", "/api/clients/dental-clinic/tickets/DC-1042",
                     "/api/clients/law-office/runbooks/search?q=vpn",
                 })
        {
            using var response = await http.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        var hit = (await http.GetFromJsonAsync<List<RunbookHit>>("/api/clients/dental-clinic/runbooks/search?q=printer"))![0];
        using var section = await http.GetAsync($"/api/clients/dental-clinic/runbooks/{hit.RunbookId}");
        Assert.Equal(HttpStatusCode.OK, section.StatusCode);
    }

    private static async Task<string?> ProblemType(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString();

    private static string Serialize(IReadOnlyList<ClientData> clients) =>
        JsonSerializer.Serialize(clients.Select(c => new { c.Info, c.Runbooks, c.Tickets }));
}
