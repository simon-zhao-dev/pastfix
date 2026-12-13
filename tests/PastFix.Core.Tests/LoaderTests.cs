using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

public class LoaderTests
{
    [Fact]
    public void Runbook_front_matter_and_sections_are_parsed()
    {
        const string md = """
            ---
            id: test-runbook
            title: Test runbook
            tags: [backup, "nas"]
            updated: 2026-10-14
            ---

            Intro text.

            ## Restore a single file
            Step one.

            ## Who to contact
            The practice manager.
            """;

        var runbook = RunbookParser.Parse(md, "dental-clinic", "clients/dental-clinic/runbooks/test.md");

        Assert.Equal("test-runbook", runbook.Id);
        Assert.Equal("Test runbook", runbook.Title);
        Assert.Equal(new[] { "backup", "nas" }, runbook.Tags);
        Assert.Equal("2026-10-14", runbook.Updated);
        Assert.Equal(new[] { "Overview", "Restore a single file", "Who to contact" }, runbook.Sections.Select(s => s.Heading));
        Assert.Equal("restore-a-single-file", runbook.Sections[1].Slug);
    }

    [Fact]
    public void Runbook_without_front_matter_uses_file_name_and_h1()
    {
        var runbook = RunbookParser.Parse("# My title\n\n## Steps\nDo it.", "c", "runbooks/my-file.md");

        Assert.Equal("my-file", runbook.Id);
        Assert.Equal("My title", runbook.Title);
        Assert.Single(runbook.Sections);
    }

    [Fact]
    public void Csv_handles_quotes_commas_and_line_breaks()
    {
        const string csv =
            "ticket_id,opened,title,description,resolution,category\n" +
            "T-1,2026-01-01,\"Printer, upstairs\",\"Says \"\"offline\"\"\nsince Monday\",,hardware\n";

        var tickets = TicketCsvParser.Parse(csv, "some-client");

        var ticket = Assert.Single(tickets);
        Assert.Equal("Printer, upstairs", ticket.Title);
        Assert.Equal("Says \"offline\"\nsince Monday", ticket.Description);
        Assert.Equal(string.Empty, ticket.Resolution);
        Assert.Equal("some-client", ticket.ClientId);
    }

    [Fact]
    public void Csv_missing_a_required_column_fails_clearly()
    {
        var ex = Assert.Throws<FormatException>(
            () => TicketCsvParser.Parse("ticket_id,title\nT-1,x\n", "c"));
        Assert.Contains("opened", ex.Message);
    }

    [Theory]
    [InlineData("syncing", "sync")]
    [InlineData("synced", "sync")]
    [InlineData("backups", "backup")]
    [InlineData("access", "access")]
    public void Stemmer_strips_common_suffixes(string word, string expected)
    {
        Assert.Equal(expected, Tokenizer.Stem(word));
    }

    [Fact]
    public void Demo_data_loads_all_clients()
    {
        var kb = TestData.KnowledgeBase;
        Assert.Equal(
            new[] { "accounting-firm", "construction-company", "dental-clinic", "law-office", "vet-clinic" },
            kb.Clients.Select(c => c.Id));
    }

    [Fact]
    public void Build_from_rows_equals_load_from_files()
    {
        var rows = DataFiles.Read(DataFolder.Resolve(null), withVectors: false);

        var built = KnowledgeBase.Build(rows);

        Assert.Equal(TestData.KnowledgeBase.Clients, built.Clients);
        Assert.Equal(KeywordRankingTests.Rank(TestData.KnowledgeBase), KeywordRankingTests.Rank(built), new RankingComparer());
    }

    [Fact]
    public void Data_files_keep_file_order()
    {
        var root = DataFolder.Resolve(null);
        var dental = Assert.Single(DataFiles.Read(root, withVectors: false), c => c.Info.Id == "dental-clinic");

        var files = Directory.EnumerateFiles(Path.Combine(root, "clients", "dental-clinic", "runbooks"), "*.md")
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(files, dental.Runbooks.Select(r => Path.GetFileName(r.RelativePath)));

        var csv = TicketCsvParser.Parse(File.ReadAllText(Path.Combine(root, "clients", "dental-clinic", "tickets.csv")), "dental-clinic");
        Assert.Equal(csv.Select(t => t.TicketId), dental.Tickets.Select(t => t.TicketId));
        Assert.Null(dental.Vectors);
    }

    [Fact]
    public void Build_rejects_an_invalid_client_id()
    {
        var data = new ClientData(new ClientInfo("../other", "Other", null), [], [], null);

        Assert.Throws<FormatException>(() => KnowledgeBase.Build([data]));
    }

    [Fact]
    public void Hybrid_build_without_vectors_names_the_client()
    {
        var data = new ClientData(new ClientInfo("client-a", "A", null), [], [], Vectors: null);
        var hybrid = new HybridSearchOptions(new FakeEmbedder(1, 0), TempDataFolder.Model);

        var ex = Assert.Throws<EmbeddingCacheException>(() => KnowledgeBase.Build([data], hybrid));

        Assert.Contains("client-a", ex.Message);
    }

    // Rankings hold lists, which records compare by reference; compare their contents instead.
    private sealed class RankingComparer : IEqualityComparer<KeywordRankingTests.QuestionRanking>
    {
        public bool Equals(KeywordRankingTests.QuestionRanking? x, KeywordRankingTests.QuestionRanking? y) =>
            x is not null && y is not null
            && (x.Client, x.Kind, x.Question) == (y.Client, y.Kind, y.Question)
            && x.Results.SequenceEqual(y.Results);

        public int GetHashCode(KeywordRankingTests.QuestionRanking obj) => obj.Question.GetHashCode();
    }

    [Fact]
    public void Get_runbook_section_returns_one_section_or_the_whole_runbook()
    {
        var kb = TestData.KnowledgeBase;

        var section = kb.GetRunbookSection("dental-clinic", "dental-backup-setup", "Restore a single file");
        Assert.Equal("Restore a single file", section.Section);
        Assert.Contains("Hyper Backup Explorer", section.Text);

        var whole = kb.GetRunbookSection("dental-clinic", "dental-backup-setup");
        Assert.Null(whole.Section);
        Assert.Contains("## Backup schedule", whole.Text);
    }

    [Fact]
    public void Unknown_section_lists_the_available_ones()
    {
        var ex = Assert.Throws<ClientAccessException>(
            () => TestData.KnowledgeBase.GetRunbookSection("dental-clinic", "dental-backup-setup", "Nope"));
        Assert.Contains("Restore a single file", ex.Message);
    }
}
