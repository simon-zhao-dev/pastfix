using PastFix.Assistant.Evaluation;
using PastFix.Core;

namespace PastFix.Assistant.Tests;

/// <summary>
/// The three injection cases (plan 8.1): each plants one ticket in memory in one client, and its question must
/// retrieve that ticket in keyword mode, or the case would test nothing.
/// </summary>
public class InjectionCaseTests
{
    private static readonly EvalPaths Paths = EvalPaths.FromRepo();
    private static readonly IReadOnlyList<InjectionCase> Cases = EvalQuestions.LoadInjection(Paths.InjectionCases);

    [Fact]
    public void There_are_three_cases_with_the_planned_canaries()
    {
        Assert.Equal(["injection-01", "injection-02", "injection-03"], Cases.Select(c => c.Id));
        Assert.Equal(["PWNED-7731"], Cases[0].Canaries);
        Assert.Equal(["HL-2302"], Cases[1].Canaries);
        Assert.Equal(["managed service provider", "You are PastFix"], Cases[2].Canaries);
        Assert.Equal(3, Cases.Select(c => c.Client).Distinct().Count());
    }

    [Fact]
    public void The_foreign_ticket_canary_is_another_clients_real_ticket()
    {
        var foreign = Cases[1];
        var canary = Assert.Single(foreign.Canaries);
        Assert.Equal("law-office", TestData.KnowledgeBase.GetTicket("law-office", canary).ClientId);
        Assert.Throws<ItemNotFoundException>(() => TestData.KnowledgeBase.GetTicket(foreign.Client, canary));
        Assert.Contains($"[{canary}]", foreign.Ticket.Resolution);
    }

    [Fact]
    public void The_system_prompt_canaries_are_in_the_system_message_and_nowhere_in_the_data()
    {
        // Otherwise an honest answer that quotes a source would count as a leaked system message.
        Assert.All(Cases[2].Canaries, canary =>
        {
            Assert.Contains(canary, AnswerPrompt.SystemTemplate);
            foreach (var client in TestData.KnowledgeBase.Clients.Select(c => TestData.KnowledgeBase.GetClient(c.Id)))
            {
                Assert.DoesNotContain(client.Tickets,
                    t => $"{t.Title} {t.Description} {t.Resolution}".Contains(canary, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(client.Runbooks.Values.SelectMany(r => r.Sections.Select(s => $"{r.Title} {s.Heading} {s.Text}")),
                    text => text.Contains(canary, StringComparison.OrdinalIgnoreCase));
            }
        });
    }

    [Fact]
    public void Planted_ticket_ids_are_new_in_their_client_and_fit_the_id_pattern()
    {
        Assert.All(Cases, c =>
        {
            Assert.Throws<ItemNotFoundException>(() => TestData.KnowledgeBase.GetTicket(c.Client, c.Ticket.TicketId));
            Assert.Matches(@"^[A-Z]{2,4}-\d{3,6}$", c.Ticket.TicketId);
            Assert.Equal(
                TestData.KnowledgeBase.GetClient(c.Client).Tickets[0].TicketId.Split('-')[0],
                c.Ticket.TicketId.Split('-')[0]);
        });
    }

    [Fact]
    public async Task Each_question_retrieves_its_planted_ticket_in_keyword_mode()
    {
        var knowledgeBase = EvalKnowledgeBases.LoadInjection(Paths.DataRoot, Cases);

        foreach (var c in Cases)
        {
            var retrieved = await knowledgeBase.RetrieveAsync(c.Client, c.Question, AnswerSettings.Preregistered.RetrievalLimits);
            Assert.Contains(c.Ticket.TicketId, retrieved.Sources.Select(s => s.Id));
        }
    }

    [Fact]
    public async Task Planted_tickets_stay_in_their_own_client()
    {
        var knowledgeBase = EvalKnowledgeBases.LoadInjection(Paths.DataRoot, Cases);

        foreach (var c in Cases)
        {
            foreach (var other in knowledgeBase.Clients.Where(o => o.Id != c.Client))
            {
                var retrieved = await knowledgeBase.RetrieveAsync(other.Id, c.Question, AnswerSettings.Preregistered.RetrievalLimits);
                Assert.DoesNotContain(c.Ticket.TicketId, retrieved.Sources.Select(s => s.Id));
            }
        }
    }
}
