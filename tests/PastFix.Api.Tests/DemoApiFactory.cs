using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Pgvector.Npgsql;
using PastFix.Api;
using PastFix.Core;
using PastFix.Storage;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>
/// The API as it runs on App Service: a state directory of the test's choosing (so a second host can start on the same
/// one, as after a restart), PASTFIX_LOAD_ID and PASTFIX_SCHEMA_VERSION when given, and a data source that counts the
/// connections the API opens to the database. Pass <see cref="Logins"/> to start on another host's database.
/// </summary>
public sealed class DemoApiFactory : ApiFactory
{
    private int _connections;

    /// <summary>The state directory (State:Path).</summary>
    public required string StateDir { get; init; }

    public Guid? LoadId { get; init; }

    public int? SchemaVersion { get; init; }

    /// <summary>An existing database (another host's); null for a new one, loaded with data/.</summary>
    public DatabaseLogins? Logins { get; init; }

    /// <summary>The API's connection string instead of the app login's: for a database that can't be reached.</summary>
    public string? AppConnectionString { get; init; }

    /// <summary>
    /// Runs before each new physical connection the API opens: a test can hold a database call (await a task) or make
    /// it fail (throw), as a slow or unreachable Neon would.
    /// </summary>
    public Func<Task>? BeforeConnect { get; init; }

    /// <summary>Connections the API opened to the database (physical ones; a pooled connection counts once).</summary>
    public int Connections => Volatile.Read(ref _connections);

    public DatabaseLogins DatabaseLogins => new(ConnectionStringValue, AppConnectionStringValue!);

    public override async Task InitializeAsync()
    {
        if (Logins is { } logins)
        {
            ConnectionStringValue = logins.Owner;
            AppConnectionStringValue = logins.App;
        }
        else
        {
            await base.InitializeAsync();
        }

        if (AppConnectionString is { } app)
        {
            AppConnectionStringValue = app;
        }
    }

    /// <summary>The newest load in the database, as the load workflow would put in PASTFIX_LOAD_ID.</summary>
    public async Task<Guid> DatabaseLoadIdAsync()
    {
        await using var dataSource = Database.CreateDataSource(ConnectionStringValue);
        await using var connection = await dataSource.OpenConnectionAsync();
        return await connection.ExecuteScalarAsync<Guid>("select load_id from data_loads order by loaded_at desc limit 1");
    }

    public UsageLedger Ledger => Services.GetRequiredService<UsageLedger>();

    protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        [StateDirectory.PathSetting] = StateDir,
        [KnowledgeBaseStartup.LoadIdSetting] = LoadId?.ToString(),
        [KnowledgeBaseStartup.SchemaVersionSetting] = SchemaVersion?.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    protected override void ReplaceServices(IServiceCollection services)
    {
        services.RemoveAll<NpgsqlDataSource>();
        services.AddSingleton(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(AppConnectionStringValue);
            builder.UseVector();
            builder.UsePhysicalConnectionInitializer(
                _ => Interlocked.Increment(ref _connections),
                _ =>
                {
                    Interlocked.Increment(ref _connections);
                    return BeforeConnect?.Invoke() ?? Task.CompletedTask;
                });
            return builder.Build();
        });
    }

    /// <summary>A new, empty state directory under the system's temp folder.</summary>
    public static string NewStateDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pastfix-test-state-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A copy of a state directory as it is now: what a process that died here would leave behind.</summary>
    public static string CopyStateDir(string dir)
    {
        var copy = NewStateDir();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        }

        return copy;
    }

    /// <summary>The answer_usage rows, quota totals and rejection counts the database holds, read as the owner.</summary>
    public static async Task<(long Rows, decimal Cost, long CpuMs, long BytesOut, int Busy)> TotalsAsync(DatabaseLogins logins)
    {
        await using var dataSource = Database.CreateDataSource(logins.Owner);
        await using var connection = await dataSource.OpenConnectionAsync();
        return await connection.QuerySingleAsync<(long, decimal, long, long, int)>(
            """
            select (select count(*) from answer_usage), (select coalesce(sum(cost_usd), 0) from answer_usage),
                   coalesce((select sum(cpu_ms) from quota_usage), 0)::bigint, coalesce((select sum(bytes_out) from quota_usage), 0)::bigint,
                   coalesce((select sum(count) from rejected_requests where reason = 'busy'), 0)::int
            """);
    }

    /// <summary>The client data the database holds, read as the owner, for comparing with a snapshot.</summary>
    public async Task<IReadOnlyList<ClientData>> DatabaseRowsAsync()
    {
        await using var dataSource = Database.CreateDataSource(ConnectionStringValue);
        return await KnowledgeStore.ReadAsync(dataSource, model: null);
    }
}
