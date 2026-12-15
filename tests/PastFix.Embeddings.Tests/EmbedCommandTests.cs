using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Embeddings.Tests;

/// <summary>The embed command over a small data folder of two clients and one question set.</summary>
public sealed class EmbedCommandTests : IDisposable
{
    private static readonly MeasuredModel Model = new(new EmbeddingModel("test/model", 2, "", "query: "), "test-model", "test/model@1", 0.01m);

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("embed-command-tests");
    private readonly RecordingGenerator _generator = new();

    public EmbedCommandTests()
    {
        File.WriteAllText(Path.Combine(DataRoot, "clients.json"), """[{"id":"client-a","name":"A"},{"id":"client-b","name":"B"}]""");
        AddClient("client-a", "A-1", "Printer offline");
        AddClient("client-b", "B-1", "Phones down");
        File.WriteAllText(Path.Combine(QuestionsFolder, "golden-questions.json"), """[{"question":"printer?"},{"question":"phones?"}]""");
    }

    private string DataRoot => Directory.CreateDirectory(Path.Combine(_root.FullName, "data")).FullName;

    private string QuestionsFolder => Directory.CreateDirectory(Path.Combine(_root.FullName, "questions")).FullName;

    public void Dispose() => _root.Delete(recursive: true);

    private void AddClient(string id, string ticketId, string title)
    {
        var folder = Directory.CreateDirectory(Path.Combine(DataRoot, "clients", id, "runbooks")).Parent!.FullName;
        File.WriteAllText(Path.Combine(folder, "runbooks", $"{id}-runbook.md"), "# Runbook\n\n## Steps\nRestart it.\n");
        File.WriteAllText(
            Path.Combine(folder, "tickets.csv"),
            $"ticket_id,client,opened,title,description,resolution,category\n{ticketId},{id},2026-01-01,{title},Desc,Fixed,hardware\n");
    }

    private Task<IReadOnlyList<RefreshReport>> Run(RefreshMode mode, StringWriter? log = null) =>
        EmbedCommand.RunAsync(
            new EmbeddingRefresher(_generator),
            EmbedCommand.Targets(Model, DataRoot, QuestionsFolder),
            mode,
            log ?? new StringWriter());

    [Fact]
    public void Targets_cover_every_client_and_question_set_in_the_per_model_layout()
    {
        var targets = EmbedCommand.Targets(Model, DataRoot, QuestionsFolder);

        Assert.Equal(
            new[]
            {
                Path.Combine(DataRoot, "clients", "client-a", "embeddings", "test-model.jsonl"),
                Path.Combine(DataRoot, "clients", "client-b", "embeddings", "test-model.jsonl"),
                Path.Combine(QuestionsFolder, "embeddings", "test-model", "golden-questions.embeddings.jsonl")
            },
            targets.Select(t => t.Path));
        Assert.Equal(new[] { "", "", "query: " }, targets.Select(t => t.Header.Prefix));
        Assert.Equal(new[] { "runbook:client-a-runbook#steps", "ticket:A-1" }, targets[0].Items.Select(i => i.Id));
        Assert.All(targets, t => Assert.Equal("test/model@1", t.Header.Digest));
    }

    [Fact]
    public async Task Extra_question_files_get_vectors_next_to_them_and_only_new_questions_are_sent()
    {
        var extraFolder = Directory.CreateDirectory(Path.Combine(_root.FullName, "answers")).FullName;
        var extra = Path.Combine(extraFolder, "unanswerable-questions.json");
        File.WriteAllText(extra, """[{"id":"u-1","question":"fax machine?"}]""");
        await Run(RefreshMode.Normal);
        _generator.Batches.Clear();

        var targets = EmbedCommand.Targets(Model, DataRoot, QuestionsFolder, [extra]);
        var reports = await EmbedCommand.RunAsync(new EmbeddingRefresher(_generator), targets, RefreshMode.Normal, new StringWriter());

        var last = targets[^1];
        Assert.Equal(Path.Combine(extraFolder, "embeddings", "test-model", "unanswerable-questions.embeddings.jsonl"), last.Path);
        Assert.True(last.IsQuestions);
        Assert.Equal("query: ", last.Header.Prefix);
        Assert.Equal(["query: fax machine?"], _generator.Batches[^1]);
        Assert.Equal(1, reports.Sum(r => r.Embedded));
    }

    [Fact]
    public void Without_a_questions_folder_only_documents_are_embedded()
    {
        Assert.All(EmbedCommand.Targets(Model, DataRoot, questionsFolder: null), t => Assert.False(t.IsQuestions));
    }

    [Fact]
    public async Task Embedding_writes_files_that_hybrid_loading_accepts()
    {
        await Run(RefreshMode.Normal);

        foreach (var client in new[] { "client-a", "client-b" })
        {
            var clientFolder = Path.Combine(DataRoot, "clients", client);
            var items = ClientPartition.Create(DataFiles.Read(DataRoot, vectorsOf: null).Single(c => c.Info.Id == client)).EmbeddingItems;
            EmbeddingCache.Load(EmbeddingPaths.ForClient(clientFolder, Model), EmbeddingCacheHeader.ForDocuments(Model.Model, Model.VersionLabel), items.ToList());
        }

        Assert.Contains("query: printer?", _generator.Sent);
    }

    [Fact]
    public async Task Second_run_checks_the_model_and_embeds_nothing()
    {
        await Run(RefreshMode.Normal);
        _generator.Batches.Clear();
        var log = new StringWriter();

        var reports = await Run(RefreshMode.Normal, log);

        Assert.All(reports, r => Assert.Equal(0, r.Embedded));
        // Three samples: the first client's runbook section and ticket, and the first question, each sent alone.
        Assert.Equal(new[] { 1, 1, 1 }, _generator.Batches.Select(b => b.Count));
        Assert.Contains("query: printer?", _generator.Sent);
        Assert.Contains("3 stored vectors match", log.ToString());
    }

    [Fact]
    public async Task A_changed_model_stops_the_run_before_anything_is_written()
    {
        await Run(RefreshMode.Normal);
        File.AppendAllText(
            Path.Combine(DataRoot, "clients", "client-b", "tickets.csv"), "B-2,client-b,2026-01-02,New ticket,Desc,Fixed,hardware\n");
        var before = File.ReadAllText(EmbeddingPaths.ForClient(Path.Combine(DataRoot, "clients", "client-b"), Model));
        _generator.Drift = 5;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(RefreshMode.Normal));

        Assert.Equal(before, File.ReadAllText(EmbeddingPaths.ForClient(Path.Combine(DataRoot, "clients", "client-b"), Model)));
    }

    [Fact]
    public async Task Dry_run_needs_no_model_and_writes_nothing()
    {
        var log = new StringWriter();

        await Run(RefreshMode.DryRun, log);

        Assert.Empty(_generator.Batches);
        Assert.False(Directory.Exists(Path.Combine(DataRoot, "clients", "client-a", "embeddings")));
        Assert.Contains("would embed 6", log.ToString());
    }
}
