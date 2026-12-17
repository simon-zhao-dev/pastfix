using Dapper;
using PastFix.Core;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>What the load command does: migrate, load, and grant the app login, all as the owner.</summary>
public class CliLoadTests
{
    [Fact]
    public async Task Cli_load_grants_the_app_role()
    {
        // The app login exists but the schema doesn't, so the role it needs isn't there yet.
        var logins = await PostgresDatabase.CreateLoginsAsync(migrate: false);
        await using var owner = Database.CreateDataSource(logins.Owner);
        await using var app = Database.CreateDataSource(logins.App);
        var clients = DataLoader.ReadDataFolder(DataFolder.Resolve(null), models: []);

        var result = await DataLoader.MigrateAndLoadAsync(owner, clients, PostgresDatabase.AppLogin);

        Assert.NotEmpty(result.Applied);
        await using var connection = await app.OpenConnectionAsync();
        Assert.True(await connection.ExecuteScalarAsync<bool>("select pg_has_role(current_user, 'pastfix_app', 'member')"));
        await using var transaction = await Database.BeginClientTransactionAsync(connection, "dental-clinic");
        Assert.True(await connection.ExecuteScalarAsync<long>("select count(*) from tickets", transaction: transaction) > 0);
    }

    [Fact]
    public async Task Load_result_line_gives_the_new_load_id_and_the_highest_migration()
    {
        var logins = await PostgresDatabase.CreateLoginsAsync(migrate: false);
        await using var owner = Database.CreateDataSource(logins.Owner);
        var clients = DataLoader.ReadDataFolder(DataFolder.Resolve(null), models: []);

        var result = await DataLoader.MigrateAndLoadAsync(owner, clients, PostgresDatabase.AppLogin);

        // The load workflow reads this line to set PASTFIX_LOAD_ID and PASTFIX_SCHEMA_VERSION.
        var match = System.Text.RegularExpressions.Regex.Match(
            result.SummaryLine, @"^PASTFIX_LOAD_RESULT load_id=(?<id>[0-9a-f-]{36}) schema_version=(?<version>\d+)$");
        Assert.True(match.Success, result.SummaryLine);
        Assert.Equal(result.Load.LoadId, Guid.Parse(match.Groups["id"].Value));
        Assert.Equal(SchemaMigrator.Scripts.Max(s => s.Version), int.Parse(match.Groups["version"].Value));
        await using var connection = await owner.OpenConnectionAsync();
        Assert.Equal(
            int.Parse(match.Groups["version"].Value),
            await connection.ExecuteScalarAsync<int>("select max(version) from schema_version"));
    }
}
