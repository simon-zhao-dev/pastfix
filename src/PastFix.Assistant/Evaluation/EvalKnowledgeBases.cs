using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Assistant.Evaluation;

/// <summary>
/// The three knowledge bases an evaluation run searches: keyword and hybrid over data/ as it is, and keyword over
/// data/ with the injection cases' tickets planted in memory. All come from the data folder's files, so the run needs
/// no database; hybrid uses stored question vectors, so it needs no live embeddings either.
/// </summary>
public sealed record EvalKnowledgeBases(KnowledgeBase Keyword, KnowledgeBase Hybrid, KnowledgeBase Injection)
{
    /// <summary>The hybrid model of the run (plan 8.3), the API's default.</summary>
    public static MeasuredModel HybridModel => EmbeddingModels.Qwen3Embedding8B;

    /// <summary>Where the stored vectors of <paramref name="questionsFile"/> live for <see cref="HybridModel"/>.</summary>
    public static string VectorsOf(string questionsFile) => EmbeddingPaths.ForQuestions(questionsFile, HybridModel);

    /// <summary>The knowledge base for one planned answer.</summary>
    public KnowledgeBase For(PlannedAnswer answer) =>
        answer.Question.Set == QuestionSet.Injection ? Injection
        : answer.Mode == AnswerEvalRunner.HybridMode ? Hybrid
        : Keyword;

    public static EvalKnowledgeBases Load(EvalPaths paths, IReadOnlyList<InjectionCase> cases)
    {
        // Every question the run asks in hybrid mode needs a stored vector; a missing file names the embed command.
        var questionSets = new[] { paths.OriginalQuestions, paths.ExactQuestions, paths.UnanswerableQuestions }
            .Select(file => EmbeddingCache.Load(
                VectorsOf(file),
                EmbeddingCacheHeader.ForQueries(HybridModel.Model, digest: null),
                QuestionTexts(file).Select(EmbeddingItem.ForQuery).ToList(),
                DataFiles.RebuildCommand(HybridModel)))
            .ToList();

        return new EvalKnowledgeBases(
            KnowledgeBase.Load(paths.DataRoot),
            KnowledgeBase.Load(paths.DataRoot, new HybridSearchOptions(new StoredQueryEmbedder(questionSets), HybridModel)),
            LoadInjection(paths.DataRoot, cases));
    }

    /// <summary>
    /// Keyword search over data/ with each case's ticket added to its own client, in memory only. Keyword mode,
    /// because the planted text has no stored vector.
    /// </summary>
    public static KnowledgeBase LoadInjection(string dataRoot, IReadOnlyList<InjectionCase> cases)
    {
        var clients = DataFiles.Read(dataRoot, vectorsOf: null)
            .Select(client => client with
            {
                Tickets = [.. client.Tickets, .. cases.Where(c => c.Client == client.Info.Id).Select(c => c.Ticket.ToTicket(client.Info.Id))]
            })
            .ToList();

        var unknown = cases.Select(c => c.Client).Except(clients.Select(c => c.Info.Id)).ToList();
        if (unknown.Count > 0)
        {
            throw new FormatException($"Injection cases name unknown clients: {string.Join(", ", unknown)}.");
        }

        return KnowledgeBase.Build(clients);
    }

    private static List<string> QuestionTexts(string path)
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray().Select(q => q.GetProperty("question").GetString()!).ToList();
    }
}
