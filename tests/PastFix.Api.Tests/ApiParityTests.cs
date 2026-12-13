using System.Net.Http.Json;
using System.Text.Json;
using PastFix.Core;

namespace PastFix.Api.Tests;

/// <summary>
/// The API must return exactly what the core library returns, for every golden question in both sets.
/// This is the proof that putting an HTTP layer (and later Postgres) in front of the search changes nothing.
/// </summary>
public class ApiParityTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private readonly HttpClient _http = factory.CreateClient();
    private static readonly KnowledgeBase Library = KnowledgeBase.Load(DataFolder.Resolve(null));

    public static TheoryData<string> QuestionFiles() => new() { "golden-questions.json", "golden-questions-exact.json" };

    [Theory]
    [MemberData(nameof(QuestionFiles))]
    public async Task Api_returns_the_same_ranking_as_the_library(string file)
    {
        var questions = Load(file);
        Assert.NotEmpty(questions);

        foreach (var q in questions)
        {
            var path = q.Kind == "ticket" ? "tickets" : "runbooks";
            var url = $"/api/clients/{q.Client}/{path}/search?max=20&q={Uri.EscapeDataString(q.Question)}";

            var viaApi = q.Kind == "ticket"
                ? (await _http.GetFromJsonAsync<List<TicketHit>>(url))!.Select(h => h.TicketId).ToList()
                : (await _http.GetFromJsonAsync<List<RunbookHit>>(url))!.Select(h => $"{h.RunbookId}#{h.Section}").ToList();

            var direct = q.Kind == "ticket"
                ? (await Library.FindSimilarTicketsAsync(q.Client, q.Question, 20)).Select(h => h.TicketId).ToList()
                : (await Library.SearchRunbooksAsync(q.Client, q.Question, 20)).Select(h => $"{h.RunbookId}#{h.Section}").ToList();

            Assert.True(direct.SequenceEqual(viaApi), $"Ranking differs for [{q.Client}] {q.Question}");
        }
    }

    private sealed record GoldenQuery(string Client, string Kind, string Question);

    private static List<GoldenQuery> Load(string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, file);
        return JsonSerializer.Deserialize<List<GoldenQuery>>(
            File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }
}
