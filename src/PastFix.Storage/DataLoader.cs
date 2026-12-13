using Dapper;
using Npgsql;
using Pgvector;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Storage;

/// <summary>One client's rows, and every model's vectors for them, ready to store.</summary>
public sealed record StoredClient(ClientData Data, IReadOnlyList<EmbeddingCache> VectorSets);

/// <summary>Writes the whole knowledge base to the database, replacing what was there.</summary>
public static class DataLoader
{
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
    /// failed load leaves the old ones in place.
    /// </summary>
    public static async Task ReplaceAllAsync(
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

        await transaction.CommitAsync(cancellationToken);
    }
}
