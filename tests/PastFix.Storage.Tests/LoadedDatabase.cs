using Npgsql;
using PastFix.Core;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// A fresh database per test class, loaded by the owner with the repo's data folder and every committed model's
/// vectors. <see cref="AppDataSource"/> connects to it as the API's login, under row-level security.
/// </summary>
public sealed class LoadedDatabase : IAsyncLifetime
{
    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public NpgsqlDataSource AppDataSource { get; private set; } = null!;

    public DatabaseLogins Logins { get; private set; } = null!;

    public static string DataRoot => DataFolder.Resolve(null);

    public async Task InitializeAsync()
    {
        Logins = await PostgresDatabase.CreateLoginsAsync();
        DataSource = Database.CreateDataSource(Logins.Owner);
        AppDataSource = Database.CreateDataSource(Logins.App);
        await DataLoader.ReplaceAllAsync(DataSource, DataLoader.ReadDataFolder(DataRoot));
    }

    public async Task DisposeAsync()
    {
        await DataSource.DisposeAsync();
        await AppDataSource.DisposeAsync();
    }
}
