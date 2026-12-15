using System.Text.Json;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Embeddings;

/// <summary>One embeddings file to bring up to date: documents of one client, or one golden-question set.</summary>
public sealed record EmbedTarget(string Path, EmbeddingCacheHeader Header, IReadOnlyList<EmbeddingItem> Items, bool IsQuestions);

/// <summary>
/// The embed command: for one model, every client's documents and every question set, written in the
/// per-model layout of <see cref="EmbeddingPaths"/>. Only texts without a stored vector are sent.
/// </summary>
public static class EmbedCommand
{
    /// <summary>
    /// Every file the model needs. Questions are included when <paramref name="questionsFolder"/> is given: every
    /// golden-questions*.json in it. <paramref name="extraQuestionFiles"/> are other question sets with a "question"
    /// field, such as the answer evaluation's unanswerable questions; their vectors go next to them in the same layout.
    /// </summary>
    public static IReadOnlyList<EmbedTarget> Targets(
        MeasuredModel model, string dataRoot, string? questionsFolder, IReadOnlyList<string>? extraQuestionFiles = null)
    {
        var root = Path.GetFullPath(dataRoot);
        var documentHeader = EmbeddingCacheHeader.ForDocuments(model.Model, model.VersionLabel);
        var targets = DataFiles.Read(root, vectorsOf: null)
            .Select(client => new EmbedTarget(
                EmbeddingPaths.ForClient(Path.Combine(root, "clients", client.Info.Id), model),
                documentHeader,
                ClientPartition.Create(client).EmbeddingItems,
                IsQuestions: false))
            .ToList();

        IEnumerable<string> goldenFiles = questionsFolder is null
            ? []
            : Directory.GetFiles(questionsFolder, "golden-questions*.json").Order(StringComparer.Ordinal);
        var questionFiles = goldenFiles.Concat(extraQuestionFiles ?? []);
        var queryHeader = EmbeddingCacheHeader.ForQueries(model.Model, model.VersionLabel);
        targets.AddRange(questionFiles.Select(file => new EmbedTarget(
            EmbeddingPaths.ForQuestions(file, model),
            queryHeader,
            QuestionTexts(file).Select(EmbeddingItem.ForQuery).ToList(),
            IsQuestions: true)));

        return targets;
    }

    /// <summary>
    /// Up to three stored vectors to re-check: the first client's first runbook section and first ticket, and the
    /// first question. Only vectors already stored with this exact header count; on a first run there are none.
    /// </summary>
    public static IReadOnlyList<CanarySample> CanarySamples(IReadOnlyList<EmbedTarget> targets)
    {
        var samples = new List<CanarySample>();
        var documents = targets.FirstOrDefault(t => !t.IsQuestions);
        if (documents is not null)
        {
            samples.AddRange(new[] { "runbook:", "ticket:" }
                .Select(kind => documents.Items.FirstOrDefault(item => item.Id.StartsWith(kind, StringComparison.Ordinal)))
                .OfType<EmbeddingItem>()
                .Select(item => Sample(documents, item))
                .OfType<CanarySample>());
        }

        var questions = targets.FirstOrDefault(t => t.IsQuestions);
        if (questions?.Items.FirstOrDefault() is { } question && Sample(questions, question) is { } sample)
        {
            samples.Add(sample);
        }

        return samples;
    }

    public static async Task<IReadOnlyList<RefreshReport>> RunAsync(
        EmbeddingRefresher refresher,
        IReadOnlyList<EmbedTarget> targets,
        RefreshMode mode,
        TextWriter log,
        CancellationToken cancellationToken = default)
    {
        // A dry run sends nothing, and --all replaces every stored vector anyway.
        if (mode == RefreshMode.Normal)
        {
            var samples = CanarySamples(targets);
            await refresher.CheckCanaryAsync(samples, cancellationToken: cancellationToken);
            log.WriteLine(samples.Count == 0
                ? "Model check: no stored vectors yet."
                : $"Model check: {samples.Count} stored vectors match the live model.");
        }

        var reports = new List<RefreshReport>();
        foreach (var target in targets)
        {
            var report = await refresher.RefreshAsync(target.Path, target.Header, target.Items, mode, cancellationToken);
            reports.Add(report);
            log.WriteLine(
                $"{Path.GetRelativePath(Directory.GetCurrentDirectory(), report.Path)}: reused {report.Reused}, "
                + $"{(mode == RefreshMode.DryRun ? "would embed" : "embedded")} {report.Embedded}, removed {report.Removed}");
        }

        log.WriteLine(
            $"Total: reused {reports.Sum(r => r.Reused)}, {(mode == RefreshMode.DryRun ? "would embed" : "embedded")} "
            + $"{reports.Sum(r => r.Embedded)}, removed {reports.Sum(r => r.Removed)}, input tokens {reports.Sum(r => r.InputTokens)}, "
            + $"cost ${reports.Sum(r => r.Cost):0.######}");
        return reports;
    }

    private static CanarySample? Sample(EmbedTarget target, EmbeddingItem item)
    {
        if (!File.Exists(target.Path))
        {
            return null;
        }

        try
        {
            var cache = EmbeddingCache.Read(target.Path);
            return cache.Header == target.Header && cache.FindVector(item) is { } stored
                ? new CanarySample(item, target.Header.Prefix, stored)
                : null;
        }
        catch (EmbeddingCacheException)
        {
            return null;
        }
    }

    private static List<string> QuestionTexts(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateArray().Select(q => q.GetProperty("question").GetString()!).ToList();
    }
}
