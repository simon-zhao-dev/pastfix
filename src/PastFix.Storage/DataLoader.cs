using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Pgvector;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Storage;

/// <summary>One client's rows, and every model's vectors for them, ready to store.</summary>
public sealed record StoredClient(ClientData Data, IReadOnlyList<EmbeddingCache> VectorSets);

/// <summary>One load: its new ID (the data_loads row) and the SHA-256 of the data it wrote.</summary>
public sealed record DataLoad(Guid LoadId, string DataSha256);

/// <summary>Writes the whole knowledge base to the database, replacing what was there.</summary>
/// <summary>The migrations a load applied, and the load it wrote.</summary>
public sealed record LoadResult(IReadOnlyList<int> Applied, DataLoad Load)
{
    /// <summary>The highest migration in the database after the load: every script has been applied by then.</summary>
    public int SchemaVersion => SchemaMigrator.Scripts.Max(s => s.Version);

    /// <summary>
    /// The load command's last line, in a form the load workflow parses to set PASTFIX_LOAD_ID and PASTFIX_SCHEMA_VERSION.
    /// </summary>
    public string SummaryLine => $"PASTFIX_LOAD_RESULT load_id={Load.LoadId} schema_version={SchemaVersion}";
}

public static partial class DataLoader
{
    /// <summary>The role migration 003 creates: the grants and the row-level security policies are for it.</summary>
    public const string AppRole = "pastfix_app";
    /// <summary>
    /// Reads a data folder, with every measured model's vectors that it has. Each vector file is checked against the
    /// client's text first, so the database never holds vectors that don't match its rows.
    /// </summary>
    public static IReadOnlyList<StoredClient> ReadDataFolder(string dataRoot, IReadOnlyList<MeasuredModel>? models = null)
    {
        models ??= EmbeddingModels.Measured;
        var root = Path.GetFullPath(dataRoot);
        return DataFiles.Read(root, vectorsOf: null)
            .Select(client =>
            {
                var folder = Path.Combine(root, "clients", client.Info.Id);
                var items = ClientPartition.Create(client).EmbeddingItems.ToList();
                var sets = models
                    .Where(model => File.Exists(EmbeddingPaths.ForClient(folder, model)))
                    .Select(model => EmbeddingCache.Load(
                        EmbeddingPaths.ForClient(folder, model),
                        EmbeddingCacheHeader.ForDocuments(model.Model, digest: null),
                        items,
                        DataFiles.RebuildCommand(model, root)))
                    .ToList();
                return new StoredClient(client, sets);
            })
            .ToList();
    }

    /// <summary>
    /// Replaces every row in one transaction, inserting in the order given, so a reload gives the same rows and a
    /// failed load leaves the old ones in place. The same transaction records a new load ID with the data's SHA-256.
    /// </summary>
    public static async Task<DataLoad> ReplaceAllAsync(
        NpgsqlDataSource dataSource, IReadOnlyList<StoredClient> clients, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Task Run(string sql, object? rows = null) =>
            connection.ExecuteAsync(new CommandDefinition(sql, rows, transaction, cancellationToken: cancellationToken));

        await Run("truncate clients cascade");
        for (var c = 0; c < clients.Count; c++)
        {
            var (info, runbooks, tickets, _) = clients[c].Data;
            await Run(
                "insert into clients (id, name, description, position) values (@Id, @Name, @Description, @Position)",
                new { info.Id, info.Name, info.Description, Position = c });

            await Run(
                """
                insert into runbooks (client_id, id, title, tags, updated, relative_path, position)
                values (@ClientId, @Id, @Title, @Tags, @Updated, @RelativePath, @Position)
                """,
                runbooks.Select((r, i) => new { ClientId = info.Id, r.Id, r.Title, Tags = r.Tags.ToArray(), r.Updated, r.RelativePath, Position = i }));

            await Run(
                """
                insert into runbook_sections (client_id, runbook_id, position, heading, slug, body)
                values (@ClientId, @RunbookId, @Position, @Heading, @Slug, @Body)
                """,
                runbooks.SelectMany(r => r.Sections.Select((s, i) =>
                    new { ClientId = info.Id, RunbookId = r.Id, Position = i, s.Heading, s.Slug, Body = s.Text })));

            await Run(
                """
                insert into tickets (client_id, ticket_id, position, opened, title, description, resolution, category)
                values (@ClientId, @TicketId, @Position, @Opened, @Title, @Description, @Resolution, @Category)
                """,
                tickets.Select((t, i) => new
                {
                    ClientId = info.Id, t.TicketId, Position = i, t.Opened, t.Title, t.Description, t.Resolution, t.Category
                }));

            foreach (var set in clients[c].VectorSets)
            {
                await Run(
                    "insert into embedding_sets (client_id, model, digest, dimensions, prefix) values (@ClientId, @Model, @Digest, @Dimensions, @Prefix)",
                    new { ClientId = info.Id, set.Header.Model, set.Header.Digest, set.Header.Dimensions, set.Header.Prefix });
                await Run(
                    """
                    insert into embeddings (client_id, model, text_hash, item_id, embedding)
                    values (@ClientId, @Model, @Hash, @Id, @Embedding)
                    """,
                    set.Entries.Select(e => new { ClientId = info.Id, set.Header.Model, e.Hash, e.Id, Embedding = new Vector(e.Vector) }));
            }
        }

        var load = new DataLoad(Guid.CreateVersion7(), Digest(clients));
        await Run("insert into data_loads (load_id, data_sha256) values (@LoadId, @DataSha256)", load);

        await transaction.CommitAsync(cancellationToken);
        return load;
    }

    /// <summary>
    /// What the load command does, as the owner: apply the migrations, replace the data, then (when given) make
    /// <paramref name="appLogin"/> a member of <see cref="AppRole"/>. The login is granted last, because the role
    /// is created by a migration.
    /// </summary>
    public static async Task<LoadResult> MigrateAndLoadAsync(
        NpgsqlDataSource ownerDataSource, IReadOnlyList<StoredClient> clients, string? appLogin, CancellationToken cancellationToken = default)
    {
        var applied = await SchemaMigrator.MigrateAsync(ownerDataSource, cancellationToken);
        var load = await ReplaceAllAsync(ownerDataSource, clients, cancellationToken);
        if (appLogin is not null)
        {
            await EnsureAppLoginAsync(ownerDataSource, appLogin, cancellationToken);
        }

        return new LoadResult(applied, load);
    }

    /// <summary>
    /// Makes an existing login a member of <see cref="AppRole"/>, the role the API connects as. Run by the owner after
    /// the migrations; the login itself is created outside (by hand in Neon, by an init script locally, by the tests),
    /// so its password never passes through here. Granting again changes nothing.
    /// </summary>
    public static async Task EnsureAppLoginAsync(NpgsqlDataSource dataSource, string login, CancellationToken cancellationToken = default)
    {
        // A role name can't be a parameter, so only plain names are accepted.
        if (!PlainRoleName().IsMatch(login))
        {
            throw new ArgumentException($"'{login}' is not a plain role name (lowercase letters, digits, underscores).", nameof(login));
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            "select exists (select from pg_roles where rolname = @login and rolcanlogin)", new { login }, cancellationToken: cancellationToken));
        if (!exists)
        {
            throw new InvalidOperationException($"There is no login role '{login}'. Create it first (create role {login} login password ...).");
        }

        await connection.ExecuteAsync(new CommandDefinition($"grant {AppRole} to {login}", cancellationToken: cancellationToken));
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex PlainRoleName();

    // Everything that is written, in order, so the same data always gives the same digest.
    private static string Digest(IReadOnlyList<StoredClient> clients)
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            void Text(string? value)
            {
                writer.Write(value is not null);
                writer.Write(value ?? "");
            }

            writer.Write(clients.Count);
            foreach (var (data, sets) in clients)
            {
                Text(data.Info.Id);
                Text(data.Info.Name);
                Text(data.Info.Description);
                writer.Write(data.Runbooks.Count);
                foreach (var runbook in data.Runbooks)
                {
                    Text(runbook.Id);
                    Text(runbook.Title);
                    writer.Write(runbook.Tags.Count);
                    foreach (var tag in runbook.Tags)
                    {
                        Text(tag);
                    }

                    Text(runbook.Updated);
                    Text(runbook.RelativePath);
                    writer.Write(runbook.Sections.Count);
                    foreach (var section in runbook.Sections)
                    {
                        Text(section.Heading);
                        Text(section.Slug);
                        Text(section.Text);
                    }
                }

                writer.Write(data.Tickets.Count);
                foreach (var t in data.Tickets)
                {
                    Text(t.TicketId);
                    Text(t.Opened);
                    Text(t.Title);
                    Text(t.Description);
                    Text(t.Resolution);
                    Text(t.Category);
                }

                writer.Write(sets.Count);
                foreach (var set in sets)
                {
                    Text(set.Header.Model);
                    Text(set.Header.Digest);
                    writer.Write(set.Header.Dimensions);
                    Text(set.Header.Prefix);
                    var entries = set.Entries.ToList();
                    writer.Write(entries.Count);
                    foreach (var (id, textHash, vector) in entries)
                    {
                        Text(id);
                        Text(textHash);
                        writer.Write(vector.Length);
                        foreach (var value in vector)
                        {
                            writer.Write(value);
                        }
                    }
                }
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }
}
