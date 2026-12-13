using PastFix.Core;

namespace PastFix.Core.Tests;

/// <summary>Exact ticket lookup: the gap found in article 3, where ticket IDs weren't searchable.</summary>
public class TicketLookupTests
{
    private readonly KnowledgeBase _kb = TestData.KnowledgeBase;

    [Fact]
    public void Ticket_is_found_by_its_exact_id()
    {
        var ticket = _kb.GetTicket("dental-clinic", "DC-1042");

        Assert.Equal("DC-1042", ticket.TicketId);
        Assert.Equal("dental-clinic", ticket.ClientId);
    }

    [Fact]
    public void Lookup_ignores_case_and_surrounding_spaces()
    {
        Assert.Equal("DC-1042", _kb.GetTicket("dental-clinic", "  dc-1042 ").TicketId);
    }

    [Fact]
    public void Another_clients_ticket_is_not_found()
    {
        Assert.Throws<ItemNotFoundException>(() => _kb.GetTicket("dental-clinic", "HL-2205"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-client")]
    public void Lookup_still_requires_a_valid_client(string? client)
    {
        Assert.Throws<ClientAccessException>(() => _kb.GetTicket(client, "DC-1042"));
    }

    [Fact]
    public void Blank_ticket_id_is_rejected()
    {
        Assert.Throws<ClientAccessException>(() => _kb.GetTicket("dental-clinic", " "));
    }
}
