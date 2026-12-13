using System.Net;
using System.Net.Http.Json;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>Client isolation over HTTP, with the database-backed API in hybrid mode.</summary>
public class IsolationEndpointTests(HybridApiFactory factory) : IClassFixture<HybridApiFactory>
{
    private readonly HttpClient _http = factory.CreateClient();

    public static TheoryData<string> AllClients() => new(TestData.KnowledgeBase.Clients.Select(c => c.Id));

    [Theory]
    [MemberData(nameof(AllClients))]
    public async Task Hybrid_search_never_returns_another_clients_ticket(string clientId)
    {
        var own = TestData.KnowledgeBase.GetClient(clientId).Tickets.Select(t => t.TicketId).ToHashSet();

        // Every golden question, including those written for other clients, whose best match is elsewhere.
        foreach (var question in QuestionFiles.All.SelectMany(QuestionFiles.Texts))
        {
            var url = $"/api/clients/{clientId}/tickets/search?max={KnowledgeBase.MaxResultsLimit}&q={Uri.EscapeDataString(question)}";
            var hits = await _http.GetFromJsonAsync<List<TicketHit>>(url);

            Assert.NotEmpty(hits!);
            Assert.All(hits!, hit => Assert.Contains(hit.TicketId, own));
        }
    }

    [Theory]
    [InlineData("not-a-client")]
    [InlineData("null")]
    [InlineData("%20")]
    [InlineData("dental_clinic")]
    [InlineData("..%2Fdental-clinic")]
    public async Task Rejected_client_is_never_embedded(string clientId)
    {
        var embedder = new FakeEmbedder(1, 0);
        await using var recording = new RecordingFactory(embedder);
        await recording.InitializeAsync();
        var http = recording.CreateClient();

        var tickets = await http.GetAsync($"/api/clients/{clientId}/tickets/search?q=outlook%20not%20syncing");
        var runbooks = await http.GetAsync($"/api/clients/{clientId}/runbooks/search?q=outlook%20not%20syncing");
        var tooLong = await http.GetAsync($"/api/clients/dental-clinic/tickets/search?q={new string('a', 1001)}");

        Assert.Contains(tickets.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound });
        Assert.Contains(runbooks.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Empty(embedder.Queries);
    }

    private sealed class RecordingFactory(IQueryEmbedder embedder) : HybridApiFactory
    {
        protected override IQueryEmbedder QueryEmbedder => embedder;
    }
}
