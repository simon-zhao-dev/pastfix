using System.Net.Http.Json;
using System.Text.Json;
using PastFix.Core;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>
/// The API must return exactly what the core library returns from files, for every golden question in both sets and
/// in both search modes: IDs, order and scores. This is the proof that putting Postgres and an HTTP layer in front of
/// the search changes nothing.
/// </summary>
public class ApiParityTests(ApiFactory keyword, HybridApiFactory hybrid) : IClassFixture<ApiFactory>, IClassFixture<HybridApiFactory>
{
    public static TheoryData<string, string> ModesAndFiles() => new()
    {
        { "keyword", "golden-questions.json" },
        { "keyword", "golden-questions-exact.json" },
        { "hybrid", "golden-questions.json" },
        { "hybrid", "golden-questions-exact.json" }
    };

    [Theory]
    [MemberData(nameof(ModesAndFiles))]
    public async Task Api_returns_the_same_ranking_as_the_library(string mode, string file)
    {
        var (http, library) = mode == "hybrid"
            ? (hybrid.CreateClient(), TestData.HybridWith(ApiFactory.HybridModel))
            : (keyword.CreateClient(), TestData.KnowledgeBase);
        var questions = Load(file);
        Assert.NotEmpty(questions);

        foreach (var q in questions)
        {
            var path = q.Kind == "ticket" ? "tickets" : "runbooks";
            var url = $"/api/clients/{q.Client}/{path}/search?mode={mode}&max=20&q={Uri.EscapeDataString(q.Question)}";

            var viaApi = q.Kind == "ticket"
                ? (await http.GetFromJsonAsync<List<TicketHit>>(url))!.Select(h => (h.TicketId, h.Score)).ToList()
                : (await http.GetFromJsonAsync<List<RunbookHit>>(url))!.Select(h => ($"{h.RunbookId}#{h.Section}", h.Score)).ToList();

            var direct = q.Kind == "ticket"
                ? (await library.FindSimilarTicketsAsync(q.Client, q.Question, 20)).Select(h => (h.TicketId, h.Score)).ToList()
                : (await library.SearchRunbooksAsync(q.Client, q.Question, 20)).Select(h => ($"{h.RunbookId}#{h.Section}", h.Score)).ToList();

            Assert.True(direct.SequenceEqual(viaApi), $"{mode}: ranking differs for [{q.Client}] {q.Question}");
        }
    }

    private sealed record GoldenQuery(string Client, string Kind, string Question);

    private static List<GoldenQuery> Load(string file) =>
        JsonSerializer.Deserialize<List<GoldenQuery>>(
            File.ReadAllText(Path.Combine(QuestionFiles.Folder, file)),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
}
