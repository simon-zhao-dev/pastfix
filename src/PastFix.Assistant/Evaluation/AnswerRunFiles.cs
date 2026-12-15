using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Embeddings;

namespace PastFix.Assistant.Evaluation;

/// <summary>
/// One answer of a run, as stored in results.jsonl (plan 8.6). <see cref="RawText"/> is the model's text exactly as it
/// streamed (all text deltas joined); the filtered text and the citations are what <see cref="CitationFilter"/> made of
/// it, so CI can re-filter the raw text and compare. <see cref="SourcesSent"/> is empty, and the model was not called,
/// when retrieval found nothing. <see cref="Error"/> is an <see cref="AnswerErrorCodes"/> value when the model call failed.
/// </summary>
public sealed record AnswerResult
{
    public required string QuestionId { get; init; }
    public required string Client { get; init; }
    public required string Mode { get; init; }
    public required string Question { get; init; }
    public required IReadOnlyList<string> SourcesSent { get; init; }
    public string RawText { get; init; } = "";
    public string FilteredText { get; init; } = "";
    public IReadOnlyList<string> RawCitations { get; init; } = [];
    public IReadOnlyList<string> ValidCitations { get; init; } = [];
    public bool Refused { get; init; }
    public bool Truncated { get; init; }
    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public decimal? CostUsd { get; init; }

    /// <summary>"openrouter" or "estimate", as in the usage table.</summary>
    public string? CostSource { get; init; }

    public int? FirstTokenMs { get; init; }
    public int? TotalMs { get; init; }
    public string? Provider { get; init; }
    public string? GenerationId { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// settings.json: everything the run was made with (plan 8.6), so CI can compare it with the pinned settings and the
/// prompt as they are today. Commits are full hashes: <see cref="PreregistrationCommit"/> is the freeze commit,
/// <see cref="RunCommit"/> the commit the run was made from. <see cref="Resumes"/> counts how often a stopped run was
/// continued; <see cref="RunDate"/> is when it first started.
/// </summary>
public sealed record AnswerRunSettings
{
    public required string Model { get; init; }
    public required string ModelSlug { get; init; }
    public required ProviderPreferences Provider { get; init; }
    public required double Temperature { get; init; }
    public required int Seed { get; init; }
    public required int MaxOutputTokens { get; init; }
    public required RetrievalLimits RetrievalLimits { get; init; }
    public required double FirstTokenTimeoutSeconds { get; init; }
    public required double TotalTimeoutSeconds { get; init; }
    public required decimal InputPricePerMillion { get; init; }
    public required decimal OutputPricePerMillion { get; init; }

    /// <summary>The slug of the embedding model behind hybrid mode.</summary>
    public required string EmbeddingModel { get; init; }

    /// <summary>The reciprocal rank fusion constant of hybrid mode.</summary>
    public required int RrfK { get; init; }

    /// <summary>Whether hybrid mode left out the keyword ranking (it must not, for this run).</summary>
    public required bool EmbeddingsOnly { get; init; }

    /// <summary>The OpenRouter base URL the answers were sent to.</summary>
    public required string BaseUrl { get; init; }

    public required string SystemPromptSha256 { get; init; }

    /// <summary>SHA-256 of each question file, keyed by its repo-relative path.</summary>
    public required IReadOnlyDictionary<string, string> QuestionFiles { get; init; }

    public required AnswerGates Gates { get; init; }
    public required int Answers { get; init; }
    public required DateTimeOffset RunDate { get; init; }
    public required string PreregistrationCommit { get; init; }
    public required string RunCommit { get; init; }
    public int Resumes { get; init; }
}

/// <summary>Reads and writes a run's files in tests/PastFix.Assistant.Tests/answer-runs/&lt;model slug&gt;/.</summary>
public static class AnswerRunFiles
{
    public const string SettingsFile = "settings.json";
    public const string ResultsFile = "results.jsonl";

    private static readonly JsonSerializerOptions Line = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The settings of a run about to start, from the pinned model, settings, prompt and gates.</summary>
    public static AnswerRunSettings SettingsFor(
        ChatModel model,
        AnswerSettings settings,
        IReadOnlyDictionary<string, string> questionFiles,
        HybridSearchOptions hybrid,
        string baseUrl,
        int answers,
        DateTimeOffset runDate,
        string preregistrationCommit,
        string runCommit) => new()
        {
            Model = model.Name,
            ModelSlug = model.Slug,
            Provider = model.Provider,
            Temperature = settings.Temperature,
            Seed = settings.Seed,
            MaxOutputTokens = settings.MaxOutputTokens,
            RetrievalLimits = settings.RetrievalLimits,
            FirstTokenTimeoutSeconds = settings.FirstTokenTimeout.TotalSeconds,
            TotalTimeoutSeconds = settings.TotalTimeout.TotalSeconds,
            InputPricePerMillion = model.InputPricePerMillion,
            OutputPricePerMillion = model.OutputPricePerMillion,
            EmbeddingModel = hybrid.Measured?.Slug ?? hybrid.Model.Name,
            RrfK = hybrid.RrfK,
            EmbeddingsOnly = hybrid.EmbeddingsOnly,
            BaseUrl = baseUrl,
            SystemPromptSha256 = Sha256(AnswerPrompt.SystemTemplate),
            QuestionFiles = questionFiles,
            Gates = AnswerGates.Preregistered,
            Answers = answers,
            RunDate = runDate,
            PreregistrationCommit = preregistrationCommit,
            RunCommit = runCommit
        };

    /// <summary>Lowercase hex SHA-256 of UTF-8 text with line endings normalised to LF.</summary>
    public static string Sha256(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));

    /// <summary>
    /// The settings that differ between two runs, by JSON name, leaving out <see cref="AnswerRunSettings.RunDate"/> and
    /// <see cref="AnswerRunSettings.Resumes"/>, which a resumed run is allowed to differ in.
    /// </summary>
    public static IReadOnlyList<string> Differences(AnswerRunSettings stored, AnswerRunSettings expected)
    {
        var a = JsonSerializer.SerializeToElement(stored, Line);
        var b = JsonSerializer.SerializeToElement(expected, Line);
        return a.EnumerateObject()
            .Select(p => p.Name)
            .Union(b.EnumerateObject().Select(p => p.Name))
            .Where(name => name is not ("runDate" or "resumes"))
            .Where(name => !(a.TryGetProperty(name, out var x) && b.TryGetProperty(name, out var y) && JsonElement.DeepEquals(x, y)))
            .ToList();
    }

    public static void WriteSettings(string path, AnswerRunSettings settings) =>
        File.WriteAllText(path, JsonSerializer.Serialize(settings, Indented) + "\n");

    public static AnswerRunSettings ReadSettings(string path) =>
        JsonSerializer.Deserialize<AnswerRunSettings>(File.ReadAllText(path), Indented)
        ?? throw new FormatException($"'{path}' is empty.");

    /// <summary>One JSON line per answer, written as soon as the answer is in, so a stopped run keeps what it paid for.</summary>
    public static void AppendResult(TextWriter writer, AnswerResult result)
    {
        writer.Write(JsonSerializer.Serialize(result, Line));
        writer.Write('\n');
        writer.Flush();
    }

    /// <summary>
    /// Every result in the file. A line that can't be read (say, the process died while writing it) is an error that
    /// names the line: the file is never repaired by guessing.
    /// </summary>
    public static IReadOnlyList<AnswerResult> ReadResults(string path) =>
        File.ReadLines(path)
            .Select((line, i) => (Line: line, Number: i + 1))
            .Where(l => l.Line.Length > 0)
            .Select(l => ReadResult(path, l.Line, l.Number))
            .ToList();

    private static AnswerResult ReadResult(string path, string line, int number)
    {
        try
        {
            return JsonSerializer.Deserialize<AnswerResult>(line, Line) ?? throw new JsonException("null");
        }
        catch (JsonException ex)
        {
            throw new FormatException(
                $"Line {number} of '{path}' is not a complete result ({ex.Message}). Look at the file and fix or remove that line by hand before resuming.");
        }
    }
}
