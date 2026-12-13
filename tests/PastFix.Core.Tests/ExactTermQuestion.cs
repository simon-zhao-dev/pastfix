using System.Text.Json;
using System.Text.Json.Serialization;

namespace PastFix.Core.Tests;

/// <summary>The kind of exact term a question contains.</summary>
public enum TermType
{
    WindowsError,
    SigninError,
    KbArticle,
    Hostname,
    Serial,
    ModelVersion,
    TicketId
}

/// <summary>Whether the question is the term alone or the term inside a sentence.</summary>
public enum TermStyle
{
    Bare,
    Sentence
}

/// <summary>
/// A question built around one exact term, such as an error code or serial number, from golden-questions-exact.json.
/// Ticket-ID questions are reported but not gated: ticket IDs aren't in the searched text.
/// </summary>
public sealed record ExactTermQuestion : ISearchQuestion
{
    public const string FileName = "golden-questions-exact.json";

    // "required" makes a missing label fail to load instead of silently taking the first enum value.
    public required string Client { get; init; }
    public required string Kind { get; init; }
    public required TermType TermType { get; init; }
    public required TermStyle Style { get; init; }
    public required string Question { get; init; }
    public required string Expected { get; init; }

    public bool IsGated => TermType != TermType.TicketId;

    public static List<ExactTermQuestion> LoadAll()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters =
            {
                new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false)
            }
        };
        var path = Path.Combine(AppContext.BaseDirectory, FileName);
        return JsonSerializer.Deserialize<List<ExactTermQuestion>>(File.ReadAllText(path), options)!;
    }
}
