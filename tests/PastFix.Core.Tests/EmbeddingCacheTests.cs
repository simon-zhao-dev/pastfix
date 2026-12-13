using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>The stored vectors: what text they're made from, the file format, and every way a file can be out of date.</summary>
public sealed class EmbeddingCacheTests : IDisposable
{
    private static readonly EmbeddingCacheHeader Header = new("test-model", "digest-1", 2, "document: ");

    private static readonly EmbeddingItem A = new("ticket:A", "Printer offline");
    private static readonly EmbeddingItem B = new("ticket:B", "Tablet cracked");

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("embedding-cache-tests");

    private string CachePath => Path.Combine(_folder.FullName, "embeddings.jsonl");

    public void Dispose() => _folder.Delete(recursive: true);

    private void WriteAAndB() =>
        EmbeddingCache.Write(CachePath, Header, [(A, [0.1f, -2.5f]), (B, [3, 4])]);

    private string LoadError(EmbeddingCacheHeader expected, params EmbeddingItem[] items) =>
        Assert.Throws<EmbeddingCacheException>(() => EmbeddingCache.Load(CachePath, expected, items)).Message;

    [Fact]
    public void Text_is_the_title_heading_and_body_without_the_keyword_boost()
    {
        var section = new RunbookSection("Lost tablet", "lost-tablet", "Mark it as lost.");
        var runbook = new Runbook("field-tablets", "c", "Field tablets", ["ipad"], null, "x.md", [section]);
        var ticket = new Ticket("T-1", "c", "2026-01-01", "Plans out of date", "Sees old drawings.", "Synced.", "tablets");

        Assert.Equal("Field tablets\nLost tablet\nMark it as lost.", EmbeddingItem.For(runbook, section).Text);
        Assert.Equal("runbook:field-tablets#lost-tablet", EmbeddingItem.For(runbook, section).Id);
        Assert.Equal("Plans out of date\nSees old drawings.\nSynced.", EmbeddingItem.For(ticket).Text);
        Assert.Equal("ticket:T-1", EmbeddingItem.For(ticket).Id);
    }

    [Fact]
    public void Entries_round_trip_through_FromEntries()
    {
        WriteAAndB();
        var file = EmbeddingCache.Read(CachePath);

        var copy = EmbeddingCache.FromEntries(file.Header, file.Entries, "database (client 'c')", "load");

        Assert.Equal(file.Header, copy.Header);
        Assert.Equal(new[] { 0.1f, -2.5f }, copy.VectorFor(A));
        Assert.Equal(EmbeddingCache.HashOf(A), Assert.Single(copy.Entries, e => e.Id == A.Id).Hash);
    }

    [Fact]
    public void FromEntries_then_Validate_reports_changed_items_with_its_source()
    {
        WriteAAndB();
        var file = EmbeddingCache.Read(CachePath);
        var copy = EmbeddingCache.FromEntries(file.Header, file.Entries, "database (client 'c')", "pastfix load");
        var changedB = B with { Text = "Tablet stolen" };

        var message = Assert.Throws<EmbeddingCacheException>(() => copy.Validate(Header, [A, changedB])).Message;

        Assert.Contains("database (client 'c')", message);
        Assert.Contains("Changed or new: ticket:B", message);
        Assert.Contains("pastfix load", message);
    }

    [Fact]
    public void FromEntries_rejects_a_vector_of_the_wrong_size()
    {
        var message = Assert.Throws<EmbeddingCacheException>(() => EmbeddingCache.FromEntries(
            Header, [("ticket:A", EmbeddingCache.HashOf(A), [1f, 2f, 3f])], "database (client 'c')", "load")).Message;

        Assert.Contains("ticket:A", message);
    }

    [Fact]
    public void Windows_line_breaks_do_not_change_the_text()
    {
        var unix = new RunbookSection("Steps", "steps", "One.\nTwo.");
        var windows = unix with { Text = "One.\r\nTwo." };
        var runbook = new Runbook("r", "c", "Title", [], null, "x.md", [unix]);

        Assert.Equal(EmbeddingItem.For(runbook, unix).Text, EmbeddingItem.For(runbook, windows).Text);
    }

    [Fact]
    public void Vectors_survive_writing_and_loading_exactly()
    {
        WriteAAndB();

        var cache = EmbeddingCache.Load(CachePath, Header, [A, B]);

        Assert.Equal(Header, cache.Header);
        Assert.Equal(new[] { 0.1f, -2.5f }, cache.VectorFor(A));
        Assert.Equal(new[] { 3f, 4f }, cache.VectorFor(B));
    }

    [Fact]
    public void The_file_has_a_header_then_one_line_per_text()
    {
        var sameTextAsA = A with { Id = "ticket:C" };
        EmbeddingCache.Write(CachePath, Header, [(A, [1, 0]), (B, [0, 1]), (sameTextAsA, [1, 0])]);

        var content = File.ReadAllText(CachePath);

        Assert.DoesNotContain("\r", content);
        Assert.EndsWith("\n", content);
        var lines = content.TrimEnd('\n').Split('\n');
        Assert.Equal("""{"model":"test-model","digest":"digest-1","dimensions":2,"prefix":"document: "}""", lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("""{"id":"ticket:A","hash":""", lines[1]);
        // 1.0f and 0.0f as little-endian bytes: 00 00 80 3F 00 00 00 00.
        Assert.EndsWith(""","vector":"AACAPwAAAAA="}""", lines[1]);

        var cache = EmbeddingCache.Load(CachePath, Header, [A, B, sameTextAsA]);
        Assert.Equal(cache.VectorFor(A), cache.VectorFor(sameTextAsA));
    }

    [Fact]
    public void A_missing_file_is_reported_with_the_command_to_run()
    {
        var message = LoadError(Header, A);

        Assert.Contains("embeddings.jsonl", message);
        Assert.Contains("doesn't exist", message);
        Assert.Contains(EmbeddingCache.RebuildCommand, message);
    }

    [Fact]
    public void New_and_changed_items_are_named()
    {
        WriteAAndB();

        var message = LoadError(Header, A, B with { Text = "Tablet stolen" }, new EmbeddingItem("ticket:D", "New"));

        Assert.Contains("Changed or new: ticket:B, ticket:D", message);
        Assert.DoesNotContain("ticket:A", message);
        Assert.DoesNotContain("No longer used", message); // B is already listed as changed
        Assert.Contains(EmbeddingCache.RebuildCommand, message);
    }

    [Fact]
    public void Deleted_items_are_named()
    {
        WriteAAndB();

        Assert.Contains("No longer used: ticket:B", LoadError(Header, A));
    }

    [Fact]
    public void A_long_list_of_items_is_shortened()
    {
        WriteAAndB();
        var items = Enumerable.Range(1, 15).Select(n => new EmbeddingItem($"ticket:{n}", $"Text {n}")).ToArray();

        Assert.Contains("ticket:10 and 5 more", LoadError(Header, items));
    }

    [Fact]
    public void A_different_model_version_dimensions_or_prefix_is_rejected()
    {
        WriteAAndB();

        Assert.Contains("'test-model'", LoadError(Header with { Model = "other" }, A, B));
        Assert.Contains("'digest-1'", LoadError(Header with { Digest = "digest-2" }, A, B));
        Assert.Contains("'2'", LoadError(Header with { Dimensions = 3 }, A, B));
        Assert.Contains("'document: '", LoadError(Header with { Prefix = "" }, A, B));
    }

    [Fact]
    public void The_model_version_is_not_checked_when_there_is_no_live_model()
    {
        WriteAAndB();

        var cache = EmbeddingCache.Load(CachePath, Header with { Digest = null }, [A, B]);

        Assert.Equal("digest-1", cache.Header.Digest);
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("<<<<<<< HEAD", 1)]
    [InlineData("{}", 1)]
    [InlineData("{header}\n<<<<<<< HEAD", 2)]
    [InlineData("{header}\n{\"id\":\"a\",\"hash\":\"h\",\"vector\":\"not base64!\"}", 2)]
    [InlineData("{header}\n{\"id\":\"a\",\"hash\":\"h\"}", 2)]
    [InlineData("{header}\n{\"id\":\"a\",\"hash\":\"h\",\"vector\":\"AACAPw==\"}", 2)] // one number instead of two
    public void A_damaged_file_is_reported_with_the_line(string content, int line)
    {
        const string header = """{"model":"test-model","digest":"digest-1","dimensions":2,"prefix":"document: "}""";
        File.WriteAllText(CachePath, content.Replace("{header}", header));

        var message = LoadError(Header, A);

        Assert.Contains($"line {line}", message);
        Assert.Contains(EmbeddingCache.RebuildCommand, message);
    }
}
