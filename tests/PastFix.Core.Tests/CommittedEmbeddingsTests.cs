using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>
/// The vectors in the repo must match the data and questions in the repo, for every model with committed vectors.
/// If one of these fails, the message names what changed and the command that rebuilds it.
/// </summary>
public class CommittedEmbeddingsTests
{
    /// <summary>Every model whose vectors are committed. A model is added here in the same commit as its files.</summary>
    public static readonly IReadOnlyList<MeasuredModel> Committed = EmbeddingModels.Measured;

    private static readonly string DataRoot = DataFolder.Resolve(null);

    public static TheoryData<string> CommittedSlugs() => new(Committed.Select(m => m.Slug));

    public static TheoryData<string, string> CommittedQuestionSets()
    {
        var data = new TheoryData<string, string>();
        foreach (var model in Committed)
        {
            foreach (var file in QuestionFiles.All)
            {
                data.Add(model.Slug, Path.GetFileName(file));
            }
        }

        return data;
    }

    /// <summary>The models whose vectors cover the answer evaluation's unanswerable questions: the OpenRouter ones, not nomic.</summary>
    public static readonly IReadOnlyList<MeasuredModel> CoveringUnanswerable = EmbeddingModels.OpenRouterCandidates;

    public static TheoryData<string> UnanswerableSlugs() => new(CoveringUnanswerable.Select(m => m.Slug));

    private static MeasuredModel BySlug(string slug) => Committed.Single(m => m.Slug == slug);

    /// <summary>Every question file with vectors for this model.</summary>
    private static IEnumerable<string> QuestionSetsOf(MeasuredModel model) =>
        CoveringUnanswerable.Contains(model) ? QuestionFiles.All.Append(QuestionFiles.Unanswerable) : QuestionFiles.All;

    [Theory]
    [MemberData(nameof(CommittedSlugs))]
    public void Committed_embeddings_match_the_data(string slug)
    {
        // Loading in hybrid mode is the check: it's the same one the server runs. Nothing is searched here.
        KnowledgeBase.Load(DataRoot, new HybridSearchOptions(new FakeEmbedder(), BySlug(slug)));
    }

    [Theory]
    [MemberData(nameof(CommittedQuestionSets))]
    public void Committed_question_embeddings_match_the_questions(string slug, string questionsFile)
    {
        QuestionFiles.LoadEmbeddings(Path.Combine(QuestionFiles.Folder, questionsFile), BySlug(slug));
    }

    [Theory]
    [MemberData(nameof(UnanswerableSlugs))]
    public void Committed_unanswerable_question_embeddings_match_the_questions(string slug)
    {
        // The answer evaluation asks these in hybrid mode with stored vectors; the embed command makes them.
        QuestionFiles.LoadEmbeddings(QuestionFiles.Unanswerable, BySlug(slug));
    }

    [Fact]
    public void The_original_question_set_is_present()
    {
        Assert.Contains("golden-questions.json", QuestionFiles.All.Select(Path.GetFileName));
    }

    [Theory]
    [MemberData(nameof(CommittedSlugs))]
    public void All_of_a_models_committed_embeddings_come_from_one_version(string slug)
    {
        // CI has no live model to compare with, but it can check that one model's files agree with each other.
        var model = BySlug(slug);
        var digests = TestData.KnowledgeBase.Clients
            .Select(c => EmbeddingPaths.ForClient(Path.Combine(DataRoot, "clients", c.Id), model))
            .Concat(QuestionSetsOf(model).Select(path => QuestionFiles.EmbeddingsPathFor(path, model)))
            .Select(path => EmbeddingCache.Read(path).Header.Digest)
            .ToList();

        Assert.Equal(TestData.KnowledgeBase.Clients.Count + QuestionSetsOf(model).Count(), digests.Count);
        Assert.False(string.IsNullOrEmpty(Assert.Single(digests.Distinct())));
    }

    [Fact]
    public void No_vector_files_are_left_in_the_old_layout()
    {
        // The loader no longer reads these, so a stray one would be silently out of date.
        Assert.Empty(Directory.GetFiles(Path.Combine(DataRoot, "clients"), "embeddings.jsonl", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(QuestionFiles.Folder, "golden-questions*.embeddings.jsonl"));
    }

    [Fact]
    public void Every_vector_folder_belongs_to_a_committed_model()
    {
        // Files for a model missing from Committed would never be checked.
        var slugs = Directory.GetDirectories(Path.Combine(DataRoot, "clients"))
            .Select(client => Path.Combine(client, EmbeddingPaths.FolderName))
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.GetFiles(folder, "*.jsonl"))
            .Select(Path.GetFileNameWithoutExtension)
            .Concat(Directory.GetDirectories(Path.Combine(QuestionFiles.Folder, EmbeddingPaths.FolderName)).Select(Path.GetFileName))
            .Distinct();

        Assert.All(slugs, slug => Assert.Contains(slug, Committed.Select(m => m.Slug)));

        var unanswerableFolder = Path.Combine(Path.GetDirectoryName(QuestionFiles.Unanswerable)!, EmbeddingPaths.FolderName);
        var unanswerableSlugs = Directory.Exists(unanswerableFolder)
            ? Directory.GetDirectories(unanswerableFolder).Select(Path.GetFileName)
            : [];
        Assert.All(unanswerableSlugs, slug => Assert.Contains(slug, CoveringUnanswerable.Select(m => m.Slug)));
    }
}
