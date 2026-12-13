using System.Net.Http.Json;
using System.Text.Json;
using PastFix.Core;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>
/// Search quality over HTTP equals the library's published numbers, in each mode. The numbers are the ones pinned in
/// GoldenQuestionTests (keyword) and ModelResultsTests (hybrid, the default model) and published in the README.
/// </summary>
public class ApiGoldenQuestionTests(ApiFactory keyword, HybridApiFactory hybrid) : IClassFixture<ApiFactory>, IClassFixture<HybridApiFactory>
{
    /// <summary>hit@1 and hit@3: original close (27), reworded (12); exact terms gated (18), ticket IDs (2).</summary>
    private static readonly Dictionary<string, ((int, int) Close, (int, int) Reworded, (int, int) Exact, (int, int) TicketIds)> Published = new()
    {
        ["keyword"] = ((27, 27), (6, 12), (16, 18), (1, 1)),
        ["hybrid"] = ((27, 27), (10, 12), (15, 18), (0, 1))
    };

    [Theory]
    [InlineData("keyword")]
    [InlineData("hybrid")]
    public async Task Hits_over_http_match_the_published_results(string mode)
    {
        var http = mode == "hybrid" ? hybrid.CreateClient() : keyword.CreateClient();
        var original = Load("golden-questions.json");
        var exact = Load("golden-questions-exact.json");
        Assert.Equal((39, 20), (original.Count, exact.Count));

        var ranks = new Dictionary<Question, int?>();
        foreach (var q in original.Concat(exact))
        {
            ranks[q] = await RankOf(http, q);
        }

        (int, int) Hits(IEnumerable<Question> group) =>
            (group.Count(q => ranks[q] <= 1), group.Count(q => ranks[q] <= 3));

        var measured = (
            Hits(original.Where(q => q.Wording == "close")),
            Hits(original.Where(q => q.Wording == "reworded")),
            Hits(exact.Where(q => q.TermType != "ticket-id")),
            Hits(exact.Where(q => q.TermType == "ticket-id")));

        Assert.Equal(Published[mode], measured);
    }

    // Rank of the expected runbook or ticket: for runbooks, its best section.
    private static async Task<int?> RankOf(HttpClient http, Question q)
    {
        var url = $"/api/clients/{q.Client}/{(q.Kind == "ticket" ? "tickets" : "runbooks")}/search"
            + $"?max={KnowledgeBase.MaxResultsLimit}&q={Uri.EscapeDataString(q.Text)}";
        var ids = q.Kind == "ticket"
            ? (await http.GetFromJsonAsync<List<TicketHit>>(url))!.Select(h => h.TicketId).ToList()
            : (await http.GetFromJsonAsync<List<RunbookHit>>(url))!.Select(h => h.RunbookId).ToList();
        var index = ids.IndexOf(q.Expected);
        return index < 0 ? null : index + 1;
    }

    private sealed record Question(string Client, string Kind, string Text, string Expected, string? Wording, string? TermType);

    private static List<Question> Load(string file)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(QuestionFiles.Folder, file)));
        return json.RootElement.EnumerateArray()
            .Select(q => new Question(
                q.GetProperty("client").GetString()!,
                q.GetProperty("kind").GetString()!,
                q.GetProperty("question").GetString()!,
                q.GetProperty("expected").GetString()!,
                q.TryGetProperty("wording", out var w) ? w.GetString()!.ToLowerInvariant() : null,
                q.TryGetProperty("termType", out var t) ? t.GetString() : null))
            .ToList();
    }
}
