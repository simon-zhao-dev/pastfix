using Microsoft.Extensions.AI;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Embeddings.Tests;

/// <summary>Records what it is asked to embed and answers with a vector made from each text's length.</summary>
public sealed class RecordingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public List<List<string>> Batches { get; } = [];

    /// <summary>Added to every vector, to stand in for a model whose weights have changed.</summary>
    public float Drift { get; set; }

    public IEnumerable<string> Sent => Batches.SelectMany(b => b);

    public static float[] VectorFor(string text) => [text.Length, 1];

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var batch = values.ToList();
        Batches.Add(batch);
        var result = new GeneratedEmbeddings<Embedding<float>>(
            batch.Select(text => new Embedding<float>(VectorFor(text).Select((v, i) => i == 1 ? v + Drift : v).ToArray())))
        {
            Usage = new UsageDetails { InputTokenCount = batch.Count * 3 },
            AdditionalProperties = new() { ["cost"] = 0.001m * batch.Count }
        };
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

public sealed class EmbeddingRefresherTests : IDisposable
{
    private static readonly EmbeddingCacheHeader Header = new("test/model", "test/model@1", 2, "");

    private static readonly EmbeddingItem A = new("ticket:A", "Printer offline");
    private static readonly EmbeddingItem B = new("ticket:B", "Tablet cracked");
    private static readonly EmbeddingItem C = new("ticket:C", "Phones down");

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("refresher-tests");
    private readonly RecordingGenerator _generator = new();

    private string CachePath => Path.Combine(_folder.FullName, "embeddings", "test-model.jsonl");

    public void Dispose() => _folder.Delete(recursive: true);

    private Task<RefreshReport> Refresh(EmbeddingItem[] items, RefreshMode mode = RefreshMode.Normal, EmbeddingCacheHeader? header = null) =>
        new EmbeddingRefresher(_generator).RefreshAsync(CachePath, header ?? Header, items, mode);

    [Fact]
    public async Task First_run_embeds_everything_and_writes_a_file_the_loader_accepts()
    {
        var report = await Refresh([A, B]);

        Assert.Equal((0, 2, 0), (report.Reused, report.Embedded, report.Removed));
        Assert.Equal(new[] { A.Text, B.Text }, _generator.Sent);
        var cache = EmbeddingCache.Load(CachePath, Header, [A, B]);
        Assert.Equal(RecordingGenerator.VectorFor(A.Text), cache.VectorFor(A));
    }

    [Fact]
    public async Task Unchanged_items_are_reused_and_not_sent()
    {
        await Refresh([A, B]);
        _generator.Batches.Clear();
        var before = File.ReadAllText(CachePath);

        var report = await Refresh([A, B]);

        Assert.Equal((2, 0, 0), (report.Reused, report.Embedded, report.Removed));
        Assert.Empty(_generator.Batches);
        Assert.Equal(before, File.ReadAllText(CachePath));
    }

    [Fact]
    public async Task Changed_item_is_the_only_one_sent_and_its_line_is_replaced()
    {
        await Refresh([A, B, C]);
        var before = File.ReadAllLines(CachePath);
        _generator.Batches.Clear();
        var changedB = B with { Text = "Tablet stolen" };

        var report = await Refresh([A, changedB, C]);

        Assert.Equal((2, 1, 1), (report.Reused, report.Embedded, report.Removed));
        Assert.Equal(new[] { "Tablet stolen" }, _generator.Sent);
        var after = File.ReadAllLines(CachePath);
        Assert.Equal(before.Length, after.Length);
        Assert.Equal(new[] { 2 }, Enumerable.Range(0, after.Length).Where(i => before[i] != after[i]));
    }

    [Fact]
    public async Task Removed_item_is_dropped_from_the_file()
    {
        await Refresh([A, B]);

        var report = await Refresh([A]);

        Assert.Equal(1, report.Removed);
        EmbeddingCache.Load(CachePath, Header, [A]);
    }

    [Fact]
    public async Task Different_header_reuses_nothing()
    {
        await Refresh([A, B]);
        _generator.Batches.Clear();

        var report = await Refresh([A, B], header: Header with { Digest = "test/model@2" });

        Assert.Equal((0, 2, 2), (report.Reused, report.Embedded, report.Removed));
        Assert.Equal(new[] { A.Text, B.Text }, _generator.Sent);
    }

    [Fact]
    public async Task All_mode_embeds_everything_again()
    {
        await Refresh([A, B]);
        _generator.Batches.Clear();

        var report = await Refresh([A, B], RefreshMode.All);

        Assert.Equal(2, report.Embedded);
        Assert.Equal(2, _generator.Sent.Count());
    }

    [Fact]
    public async Task Dry_run_sends_nothing_and_writes_nothing()
    {
        var report = await Refresh([A, B], RefreshMode.DryRun);

        Assert.Equal(2, report.Embedded);
        Assert.Empty(_generator.Batches);
        Assert.False(File.Exists(CachePath));
    }

    [Fact]
    public async Task Items_are_sent_in_batches_of_64()
    {
        var items = Enumerable.Range(0, 130).Select(i => new EmbeddingItem($"ticket:{i}", $"Problem number {i}")).ToArray();

        var report = await Refresh(items);

        Assert.Equal(new[] { 64, 64, 2 }, _generator.Batches.Select(b => b.Count));
        Assert.Equal(130 * 3, report.InputTokens);
        Assert.Equal(0.130m, report.Cost);
    }

    [Fact]
    public async Task Prefix_is_sent_but_not_hashed()
    {
        var header = Header with { Prefix = "query: " };

        await Refresh([A], header: header);

        Assert.Equal(new[] { "query: Printer offline" }, _generator.Sent);
        EmbeddingCache.Load(CachePath, header, [A]);
    }

    [Fact]
    public async Task Duplicate_texts_are_embedded_once()
    {
        var sameTextAsA = new EmbeddingItem("ticket:A2", A.Text);

        var report = await Refresh([A, sameTextAsA, B]);

        Assert.Equal(2, report.Embedded);
        Assert.Equal(new[] { A.Text, B.Text }, _generator.Sent);
        EmbeddingCache.Load(CachePath, Header, [A, sameTextAsA, B]);
    }

    [Fact]
    public async Task Damaged_file_is_rebuilt_from_scratch()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        File.WriteAllText(CachePath, "<<<<<<< HEAD\n");

        var report = await Refresh([A]);

        Assert.Equal((0, 1), (report.Reused, report.Embedded));
        EmbeddingCache.Load(CachePath, Header, [A]);
    }

    [Fact]
    public async Task Canary_within_threshold_passes()
    {
        var refresher = new EmbeddingRefresher(_generator);

        await refresher.CheckCanaryAsync([new CanarySample(A, "", RecordingGenerator.VectorFor(A.Text))]);
    }

    [Fact]
    public async Task Canary_below_threshold_stops_with_the_rerun_message()
    {
        _generator.Drift = 5;
        var refresher = new EmbeddingRefresher(_generator);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => refresher.CheckCanaryAsync([new CanarySample(A, "", RecordingGenerator.VectorFor(A.Text))]));

        Assert.Contains("ticket:A", ex.Message);
        Assert.Contains("--all", ex.Message);
    }

    [Fact]
    public async Task Canary_sends_the_samples_prefix()
    {
        var refresher = new EmbeddingRefresher(_generator);

        await refresher.CheckCanaryAsync([new CanarySample(A, "query: ", RecordingGenerator.VectorFor("query: " + A.Text))]);

        Assert.Equal(new[] { "query: Printer offline" }, _generator.Sent);
    }
}
