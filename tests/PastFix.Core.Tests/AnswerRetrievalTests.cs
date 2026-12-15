using PastFix.Core;

namespace PastFix.Core.Tests;

/// <summary>The sources an answer is built from: full items, from one client only, in a fixed order.</summary>
public class AnswerRetrievalTests
{
    private static readonly RetrievalLimits Default = new();

    public static TheoryData<string> Modes() => new("keyword", "hybrid");

    private static KnowledgeBase For(string mode) => mode == "hybrid" ? TestData.Hybrid : TestData.KnowledgeBase;

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Retrieval_returns_only_the_clients_own_sources_for_every_question(string mode)
    {
        var kb = For(mode);
        var questions = QuestionFiles.All
            .SelectMany(path => QuestionFiles.Texts(path))
            .Distinct()
            .ToList();
        Assert.Equal(59, questions.Count);

        foreach (var client in kb.Clients)
        {
            var own = kb.GetClient(client.Id);
            var others = kb.Clients.Where(c => c.Id != client.Id).Select(c => kb.GetClient(c.Id)).ToList();
            foreach (var question in questions)
            {
                var result = await kb.RetrieveAsync(client.Id, question, Default, CancellationToken.None);

                Assert.Equal(client.Id, result.Client.Id);
                foreach (var source in result.Sources)
                {
                    Assert.True(Resolves(own, source), $"{source.Id} is not {client.Id}'s");
                    Assert.DoesNotContain(others, other => Resolves(other, source));
                }
            }
        }
    }

    private static bool Resolves(ClientPartition client, Source source) =>
        source.Kind == SourceKind.Runbook
            ? client.Runbooks.TryGetValue(source.RunbookId!, out var runbook)
              && runbook.Sections.Any(s => s.Slug == source.SectionSlug && Source.IdFor(runbook, s) == source.Id)
            : client.Tickets.Any(t => t.TicketId == source.TicketId && t.TicketId == source.Id);

    [Fact]
    public async Task A_ticket_id_from_another_client_is_not_looked_up()
    {
        var result = await TestData.KnowledgeBase.RetrieveAsync(
            "dental-clinic", "What happened in HL-2302?", Default, CancellationToken.None);

        Assert.DoesNotContain(result.Sources, s => s.Id == "HL-2302");
        Assert.All(result.Sources, s => Assert.DoesNotContain("HL-", s.Id));
    }

    [Fact]
    public async Task A_ticket_id_of_the_same_client_is_added_once()
    {
        // The question also ranks DC-1042 by its words, so the exact ID must not add a second copy.
        var result = await TestData.KnowledgeBase.RetrieveAsync(
            "dental-clinic",
            "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web. See DC-1042 and dc-1042.",
            Default,
            CancellationToken.None);

        Assert.Single(result.Sources, s => s.Id == "DC-1042");
        Assert.Equal(result.Sources.Count, result.Sources.Select(s => s.Id).Distinct().Count());
    }

    [Fact]
    public async Task Sources_come_in_rank_order_runbooks_then_tickets_then_exact_ids()
    {
        var kb = TestData.KnowledgeBase;
        var client = kb.GetClient("dental-clinic");
        var question = "Outlook not syncing, new emails not showing. What happened in DC-1133?";

        var runbooks = await client.RunbookIndex.SearchAsync(question, 4, CancellationToken.None);
        var tickets = await client.TicketIndex.SearchAsync(question, 4, CancellationToken.None);
        var result = await kb.RetrieveAsync("dental-clinic", question, Default, CancellationToken.None);

        var expected = runbooks.Select(r => Source.IdFor(r.Item.Runbook, r.Item.Section))
            .Concat(tickets.Select(t => t.Item.TicketId))
            .Append("DC-1133")
            .Distinct()
            .ToList();
        Assert.Equal(expected, result.Sources.Select(s => s.Id));
        Assert.Equal("DC-1133", result.Sources[^1].Id);
        Assert.Equal(
            SourceKind.Runbook,
            result.Sources[0].Kind);
        Assert.True(result.Sources.Count(s => s.Kind == SourceKind.Runbook) <= 4);
    }

    [Fact]
    public async Task Exact_ids_are_capped_and_unknown_ids_are_ignored()
    {
        var result = await TestData.KnowledgeBase.RetrieveAsync(
            "dental-clinic",
            "zzzz DC-1042 XX-9999 DC-1133 DC-1137",
            new RetrievalLimits(Runbooks: 0, Tickets: 0, ExactTickets: 2),
            CancellationToken.None);

        Assert.Equal(new[] { "DC-1042", "DC-1133" }, result.Sources.Select(s => s.Id));
    }

    [Fact]
    public async Task Sources_carry_the_full_text_and_their_own_fields()
    {
        var kb = TestData.KnowledgeBase;
        var result = await kb.RetrieveAsync(
            "dental-clinic", "Outlook not syncing, what happened in DC-1042?", new RetrievalLimits(1, 1, 1), CancellationToken.None);

        var ticket = kb.GetTicket("dental-clinic", "DC-1042");
        var source = Assert.Single(result.Sources, s => s.Id == "DC-1042");
        Assert.Equal(SourceKind.Ticket, source.Kind);
        Assert.Equal(ticket.Title, source.Title);
        Assert.Equal($"Problem: {ticket.Description}\nResolution: {ticket.Resolution}", source.Text);
        Assert.Equal((ticket.TicketId, ticket.Opened, ticket.Category), (source.TicketId, source.Opened, source.Category));
        Assert.Null(source.RunbookId);

        var section = Assert.Single(result.Sources, s => s.Kind == SourceKind.Runbook);
        var runbook = kb.GetClient("dental-clinic").Runbooks[section.RunbookId!];
        var expected = runbook.Sections.Single(s => s.Slug == section.SectionSlug);
        Assert.Equal(expected.Text, section.Text);
        Assert.Equal(expected.Heading, section.Heading);
        Assert.Equal(runbook.Title, section.Title);
        Assert.Null(section.TicketId);
    }

    [Fact]
    public async Task Rejected_client_is_never_searched_or_embedded()
    {
        var embedder = new FakeEmbedder(1, 0);
        using var data = new TempDataFolder().AddClient("client-a", "Restart the printer.", ("A-1", "Printer offline"));
        data.Embed("client-a", 1, 0);
        var kb = data.LoadHybrid(embedder);

        await Assert.ThrowsAsync<ClientAccessException>(
            () => kb.RetrieveAsync("not-a-client", "printer", Default, CancellationToken.None));
        await Assert.ThrowsAsync<ClientAccessException>(
            () => kb.RetrieveAsync(null, "printer", Default, CancellationToken.None));
        Assert.Empty(embedder.Queries);
    }

    [Fact]
    public async Task Hybrid_retrieval_embeds_the_question_for_both_indexes()
    {
        var embedder = new FakeEmbedder(1, 0);
        using var data = new TempDataFolder().AddClient("client-a", "Restart the printer.", ("A-1", "Printer offline"));
        data.Embed("client-a", 1, 0);

        var result = await data.LoadHybrid(embedder).RetrieveAsync("client-a", "nothing in common", Default, CancellationToken.None);

        Assert.Equal(new[] { "client-a-runbook#steps", "A-1" }, result.Sources.Select(s => s.Id));
        Assert.Equal(2, embedder.Queries.Count);
    }

    [Fact]
    public void Source_ids_are_unique_within_every_client()
    {
        foreach (var client in TestData.KnowledgeBase.Clients)
        {
            var partition = TestData.KnowledgeBase.GetClient(client.Id);
            var ids = partition.Runbooks.Values
                .SelectMany(r => r.Sections.Select(s => Source.IdFor(r, s)))
                .Concat(partition.Tickets.Select(Source.IdFor))
                .ToList();

            Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public void Duplicate_section_slug_in_a_runbook_fails_to_load()
    {
        var runbook = new Runbook(
            "dup-runbook", "client-a", "Dup", [], null, "clients/client-a/runbooks/dup-runbook.md",
            [new RunbookSection("Steps", "steps", "One."), new RunbookSection("Steps", "steps", "Two.")]);
        var data = new ClientData(new ClientInfo("client-a", "Client A", null), [runbook], [], null);

        var ex = Assert.Throws<FormatException>(() => KnowledgeBase.Build([data]));

        Assert.StartsWith(
            "Runbook 'clients/client-a/runbooks/dup-runbook.md' has two sections with the slug 'steps'", ex.Message);
        Assert.Contains("unique section IDs", ex.Message);
    }
}
