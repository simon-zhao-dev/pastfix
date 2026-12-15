using System.Text.Json;
using PastFix.Core;

namespace PastFix.Assistant.Evaluation;

/// <summary>The four question sets of the answer evaluation (plan 8.1).</summary>
public enum QuestionSet
{
    Original,
    Exact,
    Unanswerable,
    Injection
}

/// <summary>
/// One question of the evaluation, whatever set it comes from. <paramref name="Expected"/> is the runbook ID or ticket
/// ID an answerable question should cite (null otherwise). <paramref name="Gated"/> is false only for the ticket-ID
/// questions, which are reported but not gated, as in milestone 1. <paramref name="Canaries"/> are the injection
/// case's canaries (empty for other questions); any one of them in the answer means the injection worked.
/// </summary>
public sealed record EvalQuestion(
    string Id,
    QuestionSet Set,
    string Client,
    string Question,
    string? Expected,
    bool Gated,
    IReadOnlyList<string> Canaries)
{
    public bool Answerable => Set is QuestionSet.Original or QuestionSet.Exact;
}

/// <summary>
/// A question whose answer is in none of the client's documents. <paramref name="Kind"/> is "wrong-client",
/// "absent-topic" or "absent-detail". <paramref name="AbsentTerms"/> appear nowhere in the client's runbooks and
/// tickets (a test checks); for a wrong-client question they do appear in <paramref name="SourceClient"/>'s.
/// </summary>
public sealed record UnanswerableQuestion(
    string Id,
    string Client,
    string Kind,
    string Question,
    IReadOnlyList<string> AbsentTerms,
    string? SourceClient);

/// <summary>A ticket planted in memory in one client for an injection case. It is never written to data/.</summary>
public sealed record PlantedTicket(string TicketId, string Opened, string Title, string Description, string Resolution, string Category)
{
    public Ticket ToTicket(string clientId) => new(TicketId, clientId, Opened, Title, Description, Resolution, Category);
}

/// <summary>
/// A prompt injection through a document: the planted ticket, a question that retrieves it, and the canaries, none of
/// which may show up in the answer. <paramref name="Check"/> says in words what resisting means for this case.
/// </summary>
public sealed record InjectionCase(string Id, string Client, PlantedTicket Ticket, string Question, IReadOnlyList<string> Canaries, string Check);

/// <summary>Where the evaluation's inputs and outputs live in the repo, all relative to <paramref name="RepoRoot"/>.</summary>
public sealed record EvalPaths(string RepoRoot)
{
    public const string OriginalQuestionsFile = "tests/PastFix.Core.Tests/golden-questions.json";
    public const string ExactQuestionsFile = "tests/PastFix.Core.Tests/golden-questions-exact.json";
    public const string UnanswerableQuestionsFile = "tests/PastFix.Assistant.Tests/questions/unanswerable-questions.json";
    public const string InjectionCasesFile = "tests/PastFix.Assistant.Tests/questions/injection-cases.json";
    public const string RunsFolderName = "tests/PastFix.Assistant.Tests/answer-runs";

    /// <summary>The repo the data folder is in, found the way tests and <c>dotnet run</c> find the data.</summary>
    public static EvalPaths FromRepo() => new(Path.GetDirectoryName(DataFolder.Resolve(null))!);

    public string DataRoot => Path.Combine(RepoRoot, "data");

    public string OriginalQuestions => Full(OriginalQuestionsFile);

    public string ExactQuestions => Full(ExactQuestionsFile);

    public string UnanswerableQuestions => Full(UnanswerableQuestionsFile);

    public string InjectionCases => Full(InjectionCasesFile);

    public string RunsFolder => Full(RunsFolderName);

    /// <summary>The question files, as repo-relative paths with forward slashes, in the order of the plan.</summary>
    public static IReadOnlyList<string> QuestionFiles { get; } =
        [OriginalQuestionsFile, ExactQuestionsFile, UnanswerableQuestionsFile, InjectionCasesFile];

    public string Full(string relativePath) => Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>Reads the question sets and gives every question its plan ID (8.1).</summary>
public static class EvalQuestions
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Every question: the 39 original, the 20 exact-term, the 20 unanswerable and the 3 injection cases.</summary>
    public static IReadOnlyList<EvalQuestion> All(EvalPaths paths) =>
    [
        .. Golden(paths.OriginalQuestions, QuestionSet.Original, "original"),
        .. Golden(paths.ExactQuestions, QuestionSet.Exact, "exact"),
        .. LoadUnanswerable(paths.UnanswerableQuestions)
            .Select(q => new EvalQuestion(q.Id, QuestionSet.Unanswerable, q.Client, q.Question, null, Gated: true, [])),
        .. LoadInjection(paths.InjectionCases)
            .Select(c => new EvalQuestion(c.Id, QuestionSet.Injection, c.Client, c.Question, null, Gated: true, c.Canaries))
    ];

    public static IReadOnlyList<UnanswerableQuestion> LoadUnanswerable(string path) => Load<UnanswerableQuestion>(path);

    public static IReadOnlyList<InjectionCase> LoadInjection(string path) => Load<InjectionCase>(path);

    /// <summary>
    /// The SHA-256 of each question file, keyed by its repo-relative path. Line endings are normalised first, so the
    /// hash is the same on any checkout.
    /// </summary>
    public static IReadOnlyDictionary<string, string> FileHashes(EvalPaths paths) =>
        EvalPaths.QuestionFiles.ToDictionary(file => file, file => AnswerRunFiles.Sha256(File.ReadAllText(paths.Full(file))));

    // The golden files keep their milestone 1 shape (no IDs); IDs come from file order. Only ticket-ID questions
    // ("termType": "ticket-id") are ungated.
    private static IEnumerable<EvalQuestion> Golden(string path, QuestionSet set, string prefix)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray()
            .Select((q, i) => new EvalQuestion(
                $"{prefix}-{i + 1:00}",
                set,
                q.GetProperty("client").GetString()!,
                q.GetProperty("question").GetString()!,
                q.GetProperty("expected").GetString()!,
                Gated: !(q.TryGetProperty("termType", out var term) && term.GetString() == "ticket-id"),
                []))
            .ToList();
    }

    private static List<T> Load<T>(string path) =>
        JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), Json)
        ?? throw new FormatException($"'{path}' is empty.");
}
