using System.Text.Json;
using System.Text.Json.Serialization;

namespace PastFix.Core.Tests;

/// <summary>Whether a question uses the data's own words or was deliberately reworded.</summary>
public enum Wording
{
    Close,
    Reworded
}

/// <summary>A question and the one runbook or ticket that should come back, from golden-questions.json.</summary>
public sealed record GoldenQuestion : ISearchQuestion
{
    // "required" makes a missing label fail to load instead of silently counting as Close.
    public required string Client { get; init; }
    public required string Kind { get; init; }
    public required Wording Wording { get; init; }
    public required string Question { get; init; }
    public required string Expected { get; init; }

    public static List<GoldenQuestion> LoadAll()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
        };
        var path = Path.Combine(AppContext.BaseDirectory, "golden-questions.json");
        return JsonSerializer.Deserialize<List<GoldenQuestion>>(File.ReadAllText(path), options)!;
    }
}
