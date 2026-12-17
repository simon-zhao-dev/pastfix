using Dapper;
using Npgsql;
using Pgvector;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Storage;

/// <summary>
/// Reads the knowledge base back from the database, in the same order as the data files, so that
/// <see cref="KnowledgeBase.Build"/> ranks exactly as it does from files.
/// </summary>
public static class KnowledgeStore
{
    /// <summary>
    /// Every client with its runbooks and tickets. With <paramref name="model"/>, each client also gets that model's
    /// vectors (or none, if it has none); they're checked against the rows when the knowledge base is built.
    /// One repeatable-read transaction, so the snapshot is consistent; it sets each client in turn, so it works for the
    /// app role under row-level security as well as for the owner.
    /// </summary>
    public static async Task<IReadOnlyList<ClientData>> ReadAsync(
        NpgsqlDataSource dataSource, EmbeddingModel? model, CancellationToken cancellationToken = default)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);

        async Task<List<T>> Query<T>(string sql, object? parameters = null) =>
            (await connection.QueryAsync<T>(new CommandDefinition(sql, parameters, transaction, cancellationToken: cancellationToken))).AsList();

        var clients = await Query<ClientRow>("select id as Id, name as Name, description as Description from clients order by position");
        var result = new List<ClientData>(clients.Count);
        foreach (var client in clients)
        {
            // Every query below filters on this client's ID, taken from its own row. Nothing is shared across clients.
            // Row-level security is the second layer: only this client's rows are visible until the next switch.
            var clientId = client.Id;
            await Database.SetClientAsync(transaction, clientId, cancellationToken);

            var sections = (await Query<SectionRow>(
                    """
                    select runbook_id as RunbookId, heading as Heading, slug as Slug, body as Body
                    from runbook_sections where client_id = @clientId order by runbook_id, position
                    """,
                    new { clientId }))
                .ToLookup(s => s.RunbookId, s => new RunbookSection(s.Heading, s.Slug, s.Body), StringComparer.Ordinal);

            var runbooks = (await Query<RunbookRow>(
                    """
                    select id as Id, title as Title, tags as Tags, updated as Updated, relative_path as RelativePath
                    from runbooks where client_id = @clientId order by position
                    """,
                    new { clientId }))
                .Select(r => new Runbook(r.Id, clientId, r.Title, r.Tags, r.Updated, r.RelativePath, sections[r.Id].ToList()))
                .ToList();

            var tickets = (await Query<TicketRow>(
                    """
                    select ticket_id as TicketId, opened as Opened, title as Title, description as Description,
                           resolution as Resolution, category as Category
                    from tickets where client_id = @clientId order by position
                    """,
                    new { clientId }))
                .Select(t => new Ticket(t.TicketId, clientId, t.Opened, t.Title, t.Description, t.Resolution, t.Category))
                .ToList();

            EmbeddingCache? vectors = null;
            if (model is not null)
            {
                var set = (await Query<SetRow>(
                        """
                        select model as Model, digest as Digest, dimensions as Dimensions, prefix as Prefix
                        from embedding_sets where client_id = @clientId and model = @model
                        """,
                        new { clientId, model = model.Name }))
                    .SingleOrDefault();
                if (set is not null)
                {
                    var entries = await Query<EmbeddingRow>(
                        """
                        select item_id as ItemId, text_hash as TextHash, embedding as Embedding
                        from embeddings where client_id = @clientId and model = @model order by item_id, text_hash
                        """,
                        new { clientId, model = model.Name });
                    vectors = EmbeddingCache.FromEntries(
                        new EmbeddingCacheHeader(set.Model, set.Digest, set.Dimensions, set.Prefix),
                        entries.Select(e => (e.ItemId, e.TextHash, e.Embedding.ToArray())),
                        $"database's vectors of model '{model.Name}' for client '{clientId}'",
                        $"the embed command for this model, then {Database.LoadCommand}");
                }
            }

            result.Add(new ClientData(new ClientInfo(clientId, client.Name, client.Description), runbooks, tickets, vectors));
        }

        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private sealed record ClientRow(string Id, string Name, string? Description);

    private sealed record SectionRow(string RunbookId, string Heading, string Slug, string Body);

    // A class, not a record: Npgsql reports text[] as Array, which no constructor matches, but a property takes it.
    private sealed class RunbookRow
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string[] Tags { get; init; } = [];
        public string? Updated { get; init; }
        public string RelativePath { get; init; } = "";
    }

    private sealed record TicketRow(string TicketId, string Opened, string Title, string Description, string Resolution, string Category);

    private sealed record SetRow(string Model, string? Digest, int Dimensions, string Prefix);

    private sealed record EmbeddingRow(string ItemId, string TextHash, Vector Embedding);
}
