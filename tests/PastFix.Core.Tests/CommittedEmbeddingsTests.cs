using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>
/// The vectors in the repo must match the data and questions in the repo. If one of these fails, the message
/// names what changed and the command to run, which needs Ollama.
/// </summary>
public class CommittedEmbeddingsTests
{
    private static readonly EmbeddingModel Model = EmbeddingModel.NomicEmbedText;

    private static readonly string DataRoot = DataFolder.Resolve(null);

    [Fact]
    public void Committed_embeddings_match_the_data()
    {
        // Loading in hybrid mode is the check: it's the same one the server runs. Nothing is searched here.
        KnowledgeBase.Load(DataRoot, new HybridSearchOptions(new FakeEmbedder(), Model));
    }

    public static TheoryData<string> QuestionSets() => new(QuestionFiles.All.Select(Path.GetFileName)!);

    [Theory]
    [MemberData(nameof(QuestionSets))]
    public void Committed_question_embeddings_match_the_questions(string questionsFile)
    {
        QuestionFiles.LoadEmbeddings(Path.Combine(AppContext.BaseDirectory, questionsFile));
    }

    [Fact]
    public void The_original_question_set_is_present()
    {
        Assert.Contains("golden-questions.json", QuestionFiles.All.Select(Path.GetFileName));
    }

    [Fact]
    public void All_committed_embeddings_come_from_the_same_model_version()
    {
        // CI has no live model to compare with, but it can check that the files agree with each other.
        var digests = TestData.KnowledgeBase.Clients
            .Select(c => Path.Combine(DataRoot, "clients", c.Id, ClientPartition.EmbeddingsFileName))
            .Concat(QuestionFiles.All.Select(QuestionFiles.EmbeddingsPathFor))
            .Select(path => EmbeddingCache.Read(path).Header.Digest)
            .ToList();

        Assert.Equal(TestData.KnowledgeBase.Clients.Count + QuestionFiles.All.Count, digests.Count);
        Assert.False(string.IsNullOrEmpty(Assert.Single(digests.Distinct())));
    }
}
