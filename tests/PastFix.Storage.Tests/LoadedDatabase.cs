using Npgsql;
using PastFix.Core;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>A fresh database per test class, loaded with the repo's data folder and every committed model's vectors.</summary>
public sealed class LoadedDatabase : IAsyncLifetime
{
    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public static string DataRoot => DataFolder.Resolve(null);

    public async Task InitializeAsync()
    {
        DataSource = await PostgresDatabase.CreateAsync();
        await DataLoader.ReplaceAllAsync(DataSource, DataLoader.ReadDataFolder(DataRoot));
    }

    public async Task DisposeAsync() => await DataSource.DisposeAsync();
}
