using System.Net.Http.Json;
using Dapper;
using PastFix.Storage;
using PastFix.TestSupport;

namespace PastFix.Api.Tests;

/// <summary>One row of answer_usage, as the answer tests read it back.</summary>
public sealed class UsageRow
{
    public Guid Id { get; init; }
    public string ClientId { get; init; } = "";
    public string Status { get; init; } = "";
    public string SearchMode { get; init; } = "";
    public string ChatModel { get; init; } = "";
    public string? Provider { get; init; }
    public string? GenerationId { get; init; }
    public int SourcesSent { get; init; }
    public bool ModelCalled { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public decimal? CostUsd { get; init; }
    public string? CostSource { get; init; }
    public bool? Refused { get; init; }
    public bool? Truncated { get; init; }
    public int? CitationsValid { get; init; }
    public int? CitationsDropped { get; init; }
    public int? IdsRemoved { get; init; }
    public int? FirstTokenMs { get; init; }
    public int? TotalMs { get; init; }
    public string? ErrorCode { get; init; }
    public DateTime? CompletedAt { get; init; }
}

/// <summary>Posting questions to the answer route and reading back the events and the usage rows.</summary>
public static class AnswerRequests
{
    public static string Url(string clientId) => $"/api/clients/{clientId}/answers";

    public static Task<HttpResponseMessage> PostAsync(HttpClient http, string clientId, string question, string? mode = null) =>
        http.PostAsJsonAsync(Url(clientId), new { question, mode });

    /// <summary>Posts a question that must start a stream, and reads the whole stream.</summary>
    public static async Task<List<SseEvent>> AnswerAsync(HttpClient http, string clientId, string question, string? mode = null)
    {
        using var response = await PostAsync(http, clientId, question, mode);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        var events = await SseReader.ReadAllAsync(response);
        Assert.All(events, e => Assert.Equal(e.Event, e.Type));
        return events;
    }

    /// <summary>The answer text as the browser shows it: every delta, in order.</summary>
    public static string Text(IEnumerable<SseEvent> events) =>
        string.Concat(events.Where(e => e.Event == "delta").Select(e => e.String("text")));

    public static List<string> Citations(IEnumerable<SseEvent> events) =>
        events.Where(e => e.Event == "citation").Select(e => e.String("id")).ToList();

    public static List<string> SourceIds(IEnumerable<SseEvent> events) =>
        events.Single(e => e.Event == "sources").Data.GetProperty("sources").EnumerateArray()
            .Select(s => s.GetProperty("id").GetString()!).ToList();

    public static async Task<List<UsageRow>> UsageRowsAsync(ApiFactory factory)
    {
        await using var dataSource = Database.CreateDataSource(factory.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync();
        return (await connection.QueryAsync<UsageRow>(
            """
            select id, client_id as ClientId, status, search_mode as SearchMode, chat_model as ChatModel, provider,
                   generation_id as GenerationId, sources_sent as SourcesSent, model_called as ModelCalled,
                   input_tokens as InputTokens, output_tokens as OutputTokens, cost_usd as CostUsd,
                   cost_source as CostSource, refused, truncated, citations_valid as CitationsValid,
                   citations_dropped as CitationsDropped, ids_removed as IdsRemoved, first_token_ms as FirstTokenMs, total_ms as TotalMs,
                   error_code as ErrorCode, completed_at as CompletedAt
            from answer_usage order by created_at, id
            """)).ToList();
    }
}
