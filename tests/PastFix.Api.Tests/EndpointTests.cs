using System.Net;
using System.Net.Http.Json;
using PastFix.Core;

namespace PastFix.Api.Tests;

public class EndpointTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _http = factory.CreateClient();

    [Fact]
    public async Task Health_reports_ok_and_the_number_of_clients()
    {
        var health = await _http.GetFromJsonAsync<HealthResponse>("/api/health");

        Assert.NotNull(health);
        Assert.Equal("ok", health.Status);
        Assert.Equal(5, health.Clients);
    }

    [Fact]
    public async Task Clients_are_listed()
    {
        var clients = await _http.GetFromJsonAsync<List<ClientInfo>>("/api/clients");

        Assert.NotNull(clients);
        Assert.Contains(clients, c => c.Id == "dental-clinic");
    }

    [Fact]
    public async Task Ticket_search_finds_the_outlook_fix()
    {
        var hits = await _http.GetFromJsonAsync<List<TicketHit>>(
            "/api/clients/dental-clinic/tickets/search?q=" +
            Uri.EscapeDataString("How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web."));

        Assert.NotNull(hits);
        Assert.Equal("DC-1042", hits[0].TicketId);
    }

    [Fact]
    public async Task Ticket_lookup_by_id_returns_the_ticket()
    {
        var ticket = await _http.GetFromJsonAsync<Ticket>("/api/clients/dental-clinic/tickets/DC-1042");

        Assert.NotNull(ticket);
        Assert.Equal("DC-1042", ticket.TicketId);
        Assert.Equal("dental-clinic", ticket.ClientId);
    }

    [Fact]
    public async Task Another_clients_ticket_id_is_not_found()
    {
        var response = await _http.GetAsync("/api/clients/dental-clinic/tickets/HL-2205");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Client_ids_are_matched_without_regard_to_case_from_the_database()
    {
        var tickets = await _http.GetFromJsonAsync<List<TicketHit>>("/api/clients/Dental-Clinic/tickets/search?q=outlook");
        var ticket = await _http.GetFromJsonAsync<Ticket>("/api/clients/DENTAL-CLINIC/tickets/dc-1042");

        Assert.NotNull(tickets);
        Assert.NotEmpty(tickets);
        Assert.All(tickets, t => Assert.StartsWith("DC-", t.TicketId));
        Assert.NotNull(ticket);
        Assert.Equal(("DC-1042", "dental-clinic"), (ticket.TicketId, ticket.ClientId));
    }

    [Fact]
    public async Task Unknown_client_is_a_bad_request()
    {
        var response = await _http.GetAsync("/api/clients/not-a-client/tickets/search?q=outlook");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_without_a_query_is_a_bad_request()
    {
        var response = await _http.GetAsync("/api/clients/dental-clinic/runbooks/search");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Runbook_section_is_returned()
    {
        var section = await _http.GetFromJsonAsync<SectionResult>(
            "/api/clients/dental-clinic/runbooks/dental-backup-setup?section=Restore%20a%20single%20file");

        Assert.NotNull(section);
        Assert.Equal("Restore a single file", section.Section);
    }
}
