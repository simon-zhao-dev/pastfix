using System.Reflection;
using Dapper;
using Npgsql;

namespace PastFix.Storage;

/// <summary>
/// Applies the numbered scripts in Sql/ (embedded in this assembly) that the database hasn't seen, in order, each in
/// its own transaction, and records them in schema_version. No framework: the scripts are plain SQL.
/// </summary>
public static class SchemaMigrator
{
    // Any fixed number: concurrent migrators (two API instances starting together) wait for each other.
    private const long LockId = 7_157_000_001;

    public static IReadOnlyList<(int Version, string Name)> Scripts { get; } = typeof(SchemaMigrator).Assembly
        .GetManifestResourceNames()
        .Where(name => name.EndsWith(".sql", StringComparison.Ordinal))
        .Select(name => (Version: int.Parse(name.Split('.')[^2].Split('_')[0]), Name: name))
        .OrderBy(s => s.Version)
        .ToList();

    /// <summary>Applies every missing script. Returns the versions applied, which is empty when it's up to date.</summary>
    public static async Task<IReadOnlyList<int>> MigrateAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        Database.RequireDirect(dataSource);
        var applied = new List<int>();
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "select pg_advisory_lock(@LockId)", new { LockId }, cancellationToken: cancellationToken));
            try
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    "create table if not exists schema_version (version int primary key, applied_at timestamptz not null default now())",
                    cancellationToken: cancellationToken));
                var done = (await connection.QueryAsync<int>(new CommandDefinition(
                    "select version from schema_version", cancellationToken: cancellationToken))).ToHashSet();

                foreach (var (version, name) in Scripts.Where(s => !done.Contains(s.Version)))
                {
                    await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                    await connection.ExecuteAsync(new CommandDefinition(Read(name), transaction: transaction, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(new CommandDefinition(
                        "insert into schema_version (version) values (@version)", new { version }, transaction, cancellationToken: cancellationToken));
                    await transaction.CommitAsync(cancellationToken);
                    applied.Add(version);
                }
            }
            finally
            {
                await connection.ExecuteAsync("select pg_advisory_unlock(@LockId)", new { LockId });
            }
        }

        if (applied.Count > 0)
        {
            // A script may have created types, such as pgvector's vector, that existing connections don't know yet.
            await dataSource.ReloadTypesAsync(cancellationToken);
        }

        return applied;
    }

    private static string Read(string name)
    {
        using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
