using PastFix.Core;

namespace PastFix.Core.Tests;

public class ClientIsolationTests
{
    private readonly KnowledgeBase _kb = TestData.KnowledgeBase;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Search_without_client_is_rejected(string? client)
    {
        var ex = Assert.Throws<ClientAccessException>(() => _kb.SearchRunbooks(client, "backup"));
        Assert.Contains("client ID is required", ex.Message);
    }

    [Fact]
    public void Unknown_client_is_rejected()
    {
        Assert.Throws<ClientAccessException>(() => _kb.FindSimilarTickets("not-a-client", "outlook"));
    }

    [Fact]
    public void Runbook_search_only_returns_the_requested_clients_runbooks()
    {
        // "firewall" and "VPN" only appear in the law office's data.
        var dental = _kb.SearchRunbooks("dental-clinic", "firewall vpn admin access", 20);
        Assert.All(dental, hit => Assert.StartsWith("dental-", hit.RunbookId));

        var law = _kb.SearchRunbooks("law-office", "backup nas restore x-ray", 20);
        Assert.All(law, hit => Assert.StartsWith("law-", hit.RunbookId));
    }

    [Fact]
    public void Ticket_search_only_returns_the_requested_clients_tickets()
    {
        var dental = _kb.FindSimilarTickets("dental-clinic", "vpn sign-in error firewall", 20);
        Assert.All(dental, hit => Assert.StartsWith("DC-", hit.TicketId));

        var law = _kb.FindSimilarTickets("law-office", "outlook sync shared mailbox x-ray", 20);
        Assert.All(law, hit => Assert.StartsWith("HL-", hit.TicketId));
    }

    // Words that appear in several clients' data, so every client's search finds something to leak.
    private const string SharedTopics =
        "outlook email backup restore x-ray imaging vpn wifi firewall tablet phishing password printer new hire";

    public static TheoryData<string> AllClients() =>
        new(TestData.KnowledgeBase.Clients.Select(c => c.Id));

    [Theory]
    [MemberData(nameof(AllClients))]
    public void Every_client_sees_only_its_own_runbooks_and_tickets(string clientId)
    {
        var client = _kb.GetClient(clientId);

        var runbooks = _kb.SearchRunbooks(clientId, SharedTopics, KnowledgeBase.MaxResultsLimit);
        Assert.NotEmpty(runbooks);
        Assert.All(runbooks, hit =>
        {
            Assert.StartsWith($"clients/{clientId}/", hit.Path);
            Assert.True(client.Runbooks.ContainsKey(hit.RunbookId), $"{hit.RunbookId} is not {clientId}'s runbook");
        });

        var tickets = _kb.FindSimilarTickets(clientId, SharedTopics, KnowledgeBase.MaxResultsLimit);
        Assert.NotEmpty(tickets);
        Assert.All(tickets, hit =>
            Assert.Contains(client.Tickets, t => t.TicketId == hit.TicketId));
    }

    [Fact]
    public void Cannot_read_another_clients_runbook_by_id()
    {
        var ex = Assert.Throws<ClientAccessException>(
            () => _kb.GetRunbookSection("dental-clinic", "law-firewall-network"));
        Assert.Contains("not found for client 'dental-clinic'", ex.Message);
    }

    [Theory]
    [InlineData("../law-office/runbooks/firewall-and-network")]
    [InlineData("..\\..\\clients.json")]
    [InlineData("/etc/passwd")]
    [InlineData("dental-backup-setup/../../x")]
    public void Path_tricks_in_runbook_id_are_rejected(string runbookId)
    {
        var ex = Assert.Throws<ClientAccessException>(
            () => _kb.GetRunbookSection("dental-clinic", runbookId));
        Assert.Contains("not a valid runbook ID", ex.Message);
    }

    [Fact]
    public void Client_ids_are_matched_without_regard_to_case()
    {
        var hits = _kb.SearchRunbooks("Dental-Clinic", "backup");
        Assert.NotEmpty(hits);
    }

    // Hybrid search. These use made-up clients whose vectors are chosen to expose a leak if there is one.

    [Fact]
    public void Hybrid_never_returns_a_closer_match_from_another_client()
    {
        // Client B matches the query perfectly, by words and by vector. Client A is as far away as possible.
        using var data = new TempDataFolder()
            .AddClient("client-a", "Unrelated text.", ("A-1", "Something else"), ("A-2", "Another thing"))
            .AddClient("client-b", "Outdated blueprints.", ("B-1", "Outdated blueprints"), ("B-2", "Outdated blueprints"))
            .Embed("client-a", -1, 0)
            .Embed("client-b", 1, 0);
        var kb = data.LoadHybrid(new FakeEmbedder(1, 0));

        var tickets = kb.FindSimilarTickets("client-a", "outdated blueprints", KnowledgeBase.MaxResultsLimit);
        var runbooks = kb.SearchRunbooks("client-a", "outdated blueprints", KnowledgeBase.MaxResultsLimit);

        Assert.Equal(new[] { "A-1", "A-2" }, tickets.Select(h => h.TicketId).Order());
        Assert.Equal(new[] { "client-a-runbook" }, runbooks.Select(h => h.RunbookId));
    }

    [Fact]
    public void Identical_text_in_two_clients_stays_separate()
    {
        // Both cache files hold the same hash. Each client must still get back only its own documents.
        using var data = new TempDataFolder()
            .AddClient("client-a", "Same text.", ("A-1", "Printer offline"))
            .AddClient("client-b", "Same text.", ("B-1", "Printer offline"))
            .Embed("client-a", 1, 0)
            .Embed("client-b", 1, 0);
        var kb = data.LoadHybrid(new FakeEmbedder(1, 0));

        Assert.Equal("A-1", Assert.Single(kb.FindSimilarTickets("client-a", "printer offline")).TicketId);
        Assert.Equal("B-1", Assert.Single(kb.FindSimilarTickets("client-b", "printer offline")).TicketId);
        Assert.Equal("client-a-runbook", Assert.Single(kb.SearchRunbooks("client-a", "same text")).RunbookId);
        Assert.Equal("client-b-runbook", Assert.Single(kb.SearchRunbooks("client-b", "same text")).RunbookId);
    }

    [Fact]
    public void Cache_from_another_client_is_rejected()
    {
        using var data = new TempDataFolder()
            .AddClient("client-a", "Text of A.", ("A-1", "Printer offline"))
            .AddClient("client-b", "Text of B.", ("B-1", "Phones down"))
            .Embed("client-a", 1, 0)
            .Embed("client-b", 1, 0);
        File.Copy(data.CachePath("client-b"), data.CachePath("client-a"), overwrite: true);

        var ex = Assert.Throws<EmbeddingCacheException>(() => data.LoadHybrid(new FakeEmbedder(1, 0)));

        Assert.Contains(data.CachePath("client-a"), ex.Message);
        Assert.Contains("ticket:A-1", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("not-a-client")]
    public void Rejected_client_is_never_embedded(string? client)
    {
        // The query may describe a client's problem, so it must not reach the embedding service without a valid client.
        using var data = new TempDataFolder()
            .AddClient("client-a", "Text of A.", ("A-1", "Printer offline"))
            .Embed("client-a", 1, 0);
        var embedder = new FakeEmbedder(1, 0);
        var kb = data.LoadHybrid(embedder);

        Assert.Throws<ClientAccessException>(() => kb.FindSimilarTickets(client, "printer"));
        Assert.Throws<ClientAccessException>(() => kb.SearchRunbooks(client, "printer"));
        Assert.Empty(embedder.Queries);
    }

    // The same checks on the demo data and its real vectors.

    [Theory]
    [MemberData(nameof(AllClients))]
    public void Every_golden_question_stays_inside_every_client(string clientId)
    {
        var client = TestData.Hybrid.GetClient(clientId);

        // Every question set, including questions meant for other clients, whose best match is in another client's
        // data. Exact terms such as serial numbers exist in only one client.
        foreach (var question in QuestionFiles.All.SelectMany(QuestionFiles.Texts))
        {
            var runbooks = TestData.Hybrid.SearchRunbooks(clientId, question, KnowledgeBase.MaxResultsLimit);
            Assert.NotEmpty(runbooks);
            Assert.All(runbooks, hit =>
            {
                Assert.StartsWith($"clients/{clientId}/", hit.Path);
                Assert.True(client.Runbooks.ContainsKey(hit.RunbookId), $"{hit.RunbookId} is not {clientId}'s runbook");
            });

            var tickets = TestData.Hybrid.FindSimilarTickets(clientId, question, KnowledgeBase.MaxResultsLimit);
            Assert.NotEmpty(tickets);
            Assert.All(tickets, hit => Assert.Contains(client.Tickets, t => t.TicketId == hit.TicketId));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-client")]
    public void Hybrid_rejects_missing_and_unknown_clients(string? client)
    {
        var question = GoldenQuestion.LoadAll()[0].Question;

        Assert.Throws<ClientAccessException>(() => TestData.Hybrid.SearchRunbooks(client, question));
        Assert.Throws<ClientAccessException>(() => TestData.Hybrid.FindSimilarTickets(client, question));
    }
}
