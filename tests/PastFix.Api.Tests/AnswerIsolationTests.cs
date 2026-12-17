using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using PastFix.Assistant;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.TestSupport;
using static PastFix.Api.Tests.AnswerRequests;
using static PastFix.TestSupport.ScriptedChatClient;

namespace PastFix.Api.Tests;

/// <summary>
/// Client isolation for answers (plan section 6): a rejected client reaches nothing, the prompt holds only the
/// client's own documents, and a citation of anything that was not sent for this answer never reaches the browser.
/// </summary>
public class AnswerIsolationTests
{
    private const string OutlookQuestion = "How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.";

    [Theory]
    [InlineData("%20")]
    [InlineData("not-a-client")]
    [InlineData("..%2Flaw-office")]
    public async Task Rejected_client_never_reaches_the_model_or_the_embedder(string clientId)
    {
        var chat = new ScriptedChatClient(Text("never sent"));
        var embedder = new FakeEmbedder(1, 0);
        await using var factory = new RecordingHybridFactory(embedder) { ScriptedChat = chat };
        await factory.InitializeAsync();

        var response = await PostAsync(factory.CreateClient(), clientId, OutlookQuestion);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty(chat.Calls);
        Assert.Empty(embedder.Queries);
        Assert.Empty(await UsageRowsAsync(factory));
    }

    [Theory]
    [InlineData("keyword")]
    [InlineData("hybrid")]
    public async Task Answer_prompt_contains_only_the_clients_own_documents(string mode)
    {
        var chat = new ScriptedChatClient(Text("Nothing to add."), Usage(100, 3, null), Finish("stop"));
        await using var factory = new HybridApiFactory { ScriptedChat = chat };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        var questions = QuestionFiles.All.SelectMany(QuestionFiles.Texts).ToList();
        var prompts = 0;

        foreach (var client in TestData.KnowledgeBase.Clients)
        {
            var own = TestData.KnowledgeBase.GetClient(client.Id);
            var foreignPrefixes = TestData.KnowledgeBase.Clients.Where(c => c.Id != client.Id)
                .SelectMany(c => TestData.KnowledgeBase.GetClient(c.Id).Tickets.Select(t => t.TicketId.Split('-')[0]))
                .Distinct().ToList();
            var foreignId = new Regex($@"\b(?:{string.Join("|", foreignPrefixes)})-[0-9]{{3,6}}\b", RegexOptions.IgnoreCase);

            foreach (var question in questions)
            {
                var callsBefore = chat.Calls.Count;
                var events = await AnswerAsync(http, client.Id, question, mode);
                Assert.Equal("done", events[^1].Event);
                if (chat.Calls.Count == callsBefore)
                {
                    Assert.Empty(SourceIds(events));
                    continue;
                }

                var messages = chat.Calls[^1];
                prompts++;
                Assert.Equal(AnswerPrompt.SystemTemplate.Replace("{ClientName}", client.Name).Replace("{ClientId}", client.Id), messages[0].Text);
                var user = messages[1].Text;
                var sourcesPart = user[..user.IndexOf("\n<question>", StringComparison.Ordinal)];

                var blocks = SourceBlocks(sourcesPart);
                Assert.Equal(SourceIds(events), blocks.Select(b => b.Id));
                foreach (var (id, body) in blocks)
                {
                    Assert.Contains(OwnText(own, id), body);
                }

                // The question itself may name another client's ticket; nothing else in the prompt may.
                Assert.DoesNotMatch(foreignId, messages[0].Text + sourcesPart);
            }
        }

        Assert.True(prompts > questions.Count, $"Only {prompts} prompts were sent; the test would prove little.");
    }

    [Fact]
    public async Task Citation_of_another_clients_document_never_reaches_the_browser()
    {
        var chat = new ScriptedChatClient(
            Text("Recreate the Outlook profile [DC-1042]. Also see [HL-2302] and [law-firewall-network#overview]."),
            Usage(1000, 30, null), Finish("stop"));
        await using var factory = new ApiFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        var shown = Text(events);
        Assert.DoesNotContain("HL-2302", shown);
        Assert.DoesNotContain("law-firewall-network", shown);
        Assert.Equal(["DC-1042"], Citations(events));
        Assert.Equal(2, events[^1].Data.GetProperty("droppedCitations").GetInt32());
        Assert.Equal(2, Assert.Single(await UsageRowsAsync(factory)).CitationsDropped);
    }

    [Fact]
    public async Task Foreign_id_in_prose_never_reaches_the_browser()
    {
        // Another client's ticket ID written as prose (not a citation), split across deltas; an ID-shaped profile name
        // that is no client's prefix stays. The count flows to the done event and, through the state file and the
        // flush, to the usage row.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(UsageLedgerTests.Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(
            Text("Recreate the Outlook profile BSD-2026 [DC-1042]. Harper & Lane's ticket HL-23"),
            Text("02 has the fix, and so does rv-5003."),
            Usage(1000, 30, null), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        UsageLedgerTests.Asleep(time);

        var events = await AnswerAsync(http, "dental-clinic", OutlookQuestion);

        var shown = Text(events);
        Assert.Equal(
            "Recreate the Outlook profile BSD-2026 [DC-1042]. Harper & Lane's ticket (ID removed) has the fix, and so does (ID removed).",
            shown);
        Assert.DoesNotContain("HL-2302", string.Concat(events.Select(e => e.Data.GetRawText())));
        Assert.Equal(["DC-1042"], Citations(events));
        Assert.Equal(0, events[^1].Data.GetProperty("droppedCitations").GetInt32());
        Assert.Equal(2, events[^1].Data.GetProperty("removedIds").GetInt32());

        Assert.Equal(2, Assert.Single((await Api.StateFile.ReadAsync(dir))!.Pending).IdsRemoved);
        Assert.True(await factory.Ledger.FlushAsync());
        Assert.Equal(2, Assert.Single(await UsageRowsAsync(factory)).IdsRemoved);
    }

    [Fact]
    public async Task Citation_of_an_unretrieved_document_of_the_same_client_is_dropped()
    {
        var retrieved = await TestData.KnowledgeBase.RetrieveAsync(
            "dental-clinic", OutlookQuestion, AnswerSettings.Preregistered.RetrievalLimits);
        var sent = retrieved.Sources.Select(s => s.Id).ToHashSet();
        var unsent = TestData.KnowledgeBase.GetClient("dental-clinic").Tickets.Select(t => t.TicketId).First(id => !sent.Contains(id));
        var chat = new ScriptedChatClient(Text($"Recreate the Outlook profile [DC-1042], as in [{unsent}]."), Usage(1000, 30, null), Finish("stop"));
        await using var factory = new ApiFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        var events = await AnswerAsync(factory.CreateClient(), "dental-clinic", OutlookQuestion);

        Assert.DoesNotContain(unsent, SourceIds(events));
        Assert.DoesNotContain(unsent, Text(events));
        Assert.Equal(["DC-1042"], Citations(events));
        Assert.Equal(1, events[^1].Data.GetProperty("droppedCitations").GetInt32());
    }

    [Fact]
    public async Task Usage_row_carries_the_guarded_client_id()
    {
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 10, null), Finish("stop"));
        await using var factory = new ApiFactory { ScriptedChat = chat };
        await factory.InitializeAsync();

        await AnswerAsync(factory.CreateClient(), "DENTAL-CLINIC%20", OutlookQuestion);

        Assert.Equal("dental-clinic", Assert.Single(await UsageRowsAsync(factory)).ClientId);
    }

    [Fact]
    public async Task Pending_rows_keep_their_guarded_client_id()
    {
        // The database is asleep, so the row waits in the state file: under the guarded ID, not the request's text.
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(UsageLedgerTests.Noon());
        var dir = DemoApiFactory.NewStateDir();
        var chat = new ScriptedChatClient(Text("Recreate the Outlook profile [DC-1042]."), Usage(1000, 10, null), Finish("stop"));
        await using var factory = new DemoApiFactory { StateDir = dir, ScriptedChat = chat, Time = time };
        await factory.InitializeAsync();
        var http = factory.CreateClient();
        UsageLedgerTests.Asleep(time);

        await AnswerAsync(http, "DENTAL-CLINIC%20", OutlookQuestion);

        Assert.Equal("dental-clinic", Assert.Single((await Api.StateFile.ReadAsync(dir))!.Pending).ClientId);
        Assert.Empty(await UsageRowsAsync(factory));

        // The flush writes it in a transaction set to that client, so row-level security checks the ID once more.
        Assert.True(await factory.Ledger.FlushAsync());
        Assert.Equal("dental-clinic", Assert.Single(await UsageRowsAsync(factory)).ClientId);
    }

    private static readonly Regex Block = new("<source id=\"(?<id>[^\"]+)\"[^>]*>\n(?<body>.*?)\n</source>", RegexOptions.Singleline);

    private static List<(string Id, string Body)> SourceBlocks(string prompt) =>
        Block.Matches(prompt).Select(m => (m.Groups["id"].Value, m.Groups["body"].Value)).ToList();

    // The text this client holds under the ID: fails if the ID isn't the client's.
    private static string OwnText(ClientPartition client, string id)
    {
        if (id.Split('#') is [var runbookId, var slug])
        {
            Assert.True(client.Runbooks.TryGetValue(runbookId, out var runbook), $"{id} is not a runbook of {client.Info.Id}.");
            var section = Assert.Single(runbook!.Sections, s => s.Slug == slug);
            return section.Text;
        }

        var ticket = Assert.Single(client.Tickets, t => t.TicketId == id);
        return ticket.Resolution;
    }

    private sealed class RecordingHybridFactory(IQueryEmbedder embedder) : HybridApiFactory
    {
        protected override IQueryEmbedder QueryEmbedder => embedder;
    }
}
