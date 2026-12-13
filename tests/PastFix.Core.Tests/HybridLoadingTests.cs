using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>Loading a knowledge base in hybrid mode: it either has every vector it needs or it doesn't load.</summary>
public sealed class HybridLoadingTests : IDisposable
{
    private readonly TempDataFolder _data = new TempDataFolder()
        .AddClient("client-a", "Restart the printer.", ("A-1", "Printer offline"), ("A-2", "Tablet cracked"))
        .AddClient("client-b", "Call the carrier.", ("B-1", "Phones down"));

    public void Dispose() => _data.Dispose();

    [Fact]
    public void Hybrid_search_finds_documents_that_share_no_words_with_the_query()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var embedder = new FakeEmbedder(1, 0);
        var hybrid = _data.LoadHybrid(embedder);
        var keyword = KnowledgeBase.Load(_data.Root);

        Assert.Empty(keyword.FindSimilarTickets("client-a", "nothing in common"));
        Assert.Empty(keyword.SearchRunbooks("client-a", "nothing in common"));
        Assert.Equal(new[] { "A-1", "A-2" }, hybrid.FindSimilarTickets("client-a", "nothing in common").Select(h => h.TicketId));
        Assert.Equal("client-a-runbook", Assert.Single(hybrid.SearchRunbooks("client-a", "nothing in common")).RunbookId);
        Assert.Equal(new[] { "nothing in common", "nothing in common" }, embedder.Queries);
    }

    [Fact]
    public async Task Search_passes_the_callers_cancellation_token_to_the_embedder()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var embedder = new FakeEmbedder(1, 0);
        var hybrid = _data.LoadHybrid(embedder);
        using var cancellation = new CancellationTokenSource();

        await hybrid.FindSimilarTicketsAsync("client-a", "printer", cancellationToken: cancellation.Token);
        Assert.Equal(cancellation.Token, embedder.LastToken);

        await hybrid.SearchRunbooksAsync("client-a", "printer", cancellationToken: cancellation.Token);
        Assert.Equal(cancellation.Token, embedder.LastToken);
    }

    [Fact]
    public async Task Rejected_client_fails_before_the_first_await()
    {
        // The guard throws inside the task, so callers that await it see ClientAccessException, and nothing is embedded.
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var embedder = new FakeEmbedder(1, 0);
        var hybrid = _data.LoadHybrid(embedder);

        await Assert.ThrowsAsync<ClientAccessException>(() => hybrid.SearchRunbooksAsync("not-a-client", "printer"));
        await Assert.ThrowsAsync<ClientAccessException>(() => hybrid.FindSimilarTicketsAsync(null, "printer"));
        Assert.Empty(embedder.Queries);
    }

    [Fact]
    public void One_client_without_vectors_stops_loading()
    {
        _data.Embed("client-a", 1, 0);

        var ex = Assert.Throws<EmbeddingCacheException>(() => _data.LoadHybrid(new FakeEmbedder(1, 0)));

        Assert.Contains(_data.CachePath("client-b"), ex.Message);

        // The command must update this model's vectors in this data folder, not the repo's own.
        Assert.Contains($"embed --model test-model --DataPath \"{_data.Root}\"", ex.Message);
    }

    [Fact]
    public void Hybrid_loading_from_files_needs_the_measured_model()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var withoutSlug = new HybridSearchOptions(new FakeEmbedder(1, 0), TempDataFolder.Model);

        var ex = Assert.Throws<ArgumentException>(() => KnowledgeBase.Load(_data.Root, withoutSlug));

        Assert.Contains("measured model", ex.Message);
    }

    [Fact]
    public void Vectors_of_another_model_are_not_read()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var other = TempDataFolder.Measured with { Slug = "other-model" };

        var ex = Assert.Throws<EmbeddingCacheException>(
            () => KnowledgeBase.Load(_data.Root, new HybridSearchOptions(new FakeEmbedder(1, 0), other) { ModelDigest = TempDataFolder.ModelDigest }));

        Assert.Contains("other-model.jsonl", ex.Message);
        Assert.Contains("doesn't exist", ex.Message);
    }

    [Fact]
    public void Rebuild_hint_for_nomic_points_at_where_its_vectors_are_made()
    {
        Assert.Contains("msp-runbook-mcp", DataFiles.RebuildCommand(EmbeddingModels.Nomic));
        Assert.Equal(
            "dotnet run --project src/PastFix.Cli -- embed --model qwen-qwen3-embedding-8b",
            DataFiles.RebuildCommand(EmbeddingModels.Qwen3Embedding8B));
    }

    [Fact]
    public void Changed_data_stops_loading_in_hybrid_mode_only()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);
        var csv = Path.Combine(_data.Root, "clients", "client-a", "tickets.csv");
        File.WriteAllText(csv, File.ReadAllText(csv).Replace("Tablet cracked", "Tablet stolen"));

        var ex = Assert.Throws<EmbeddingCacheException>(() => _data.LoadHybrid(new FakeEmbedder(1, 0)));

        Assert.Contains("Changed or new: ticket:A-2", ex.Message);
        Assert.NotNull(KnowledgeBase.Load(_data.Root));
    }

    [Fact]
    public void A_different_live_model_version_stops_loading()
    {
        _data.Embed("client-a", 1, 0).Embed("client-b", 1, 0);

        var ex = Assert.Throws<EmbeddingCacheException>(
            () => _data.LoadHybrid(new FakeEmbedder(1, 0), liveDigest: "digest-2"));

        Assert.Contains("model version 'digest-1'", ex.Message);
        Assert.NotNull(_data.LoadHybrid(new FakeEmbedder(1, 0), liveDigest: null));
    }
}
