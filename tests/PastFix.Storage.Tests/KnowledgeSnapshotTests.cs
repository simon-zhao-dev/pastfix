using PastFix.Core;
using PastFix.Core.Search;
using PastFix.Storage;

namespace PastFix.Storage.Tests;

/// <summary>
/// The knowledge snapshot the API starts from instead of the database: it ranks exactly like the database it was read
/// from, and a file for another load or with any changed byte is not read.
/// </summary>
public class KnowledgeSnapshotTests(LoadedDatabase db) : IClassFixture<LoadedDatabase>
{
    [Fact]
    public async Task Snapshot_knowledge_base_ranks_like_the_database()
    {
        var rows = await KnowledgeStore.ReadAsync(db.AppDataSource, model: null);
        var loadId = Guid.NewGuid();
        var path = TempPath(loadId);

        KnowledgeSnapshot.Write(path, loadId, rows);
        var fromSnapshot = KnowledgeSnapshot.TryRead(path, loadId);

        Assert.NotNull(fromSnapshot);
        // Both golden sets: the 59 questions' top 20 IDs and scores, against the database and the M1 keyword snapshot.
        var expected = KeywordRankings.Rank(KnowledgeBase.Build(rows));
        var actual = KeywordRankings.Rank(KnowledgeBase.Build(fromSnapshot));
        Assert.Equal(59, actual.Count);
        Assert.True(KeywordRankings.SameRankings(expected, actual));
        Assert.True(KeywordRankings.SameRankings(KeywordRankings.ReadSnapshot(), actual));
        Assert.Equal(rows.Select(c => c.Info), fromSnapshot.Select(c => c.Info));
    }

    [Fact]
    public async Task Snapshot_for_another_load_or_with_a_changed_byte_is_not_read()
    {
        var rows = await KnowledgeStore.ReadAsync(db.AppDataSource, model: null);
        var loadId = Guid.NewGuid();
        var path = TempPath(loadId);
        KnowledgeSnapshot.Write(path, loadId, rows);
        var bytes = await File.ReadAllBytesAsync(path);

        Assert.Null(KnowledgeSnapshot.TryRead(path, Guid.NewGuid()));
        Assert.Null(KnowledgeSnapshot.TryRead(TempPath(Guid.NewGuid()), loadId));
        foreach (var at in new[] { 0, bytes.Length / 3, bytes.Length / 2, bytes.Length - 1 })
        {
            var changed = (byte[])bytes.Clone();
            changed[at] ^= 0x01;
            await File.WriteAllBytesAsync(path, changed);
            Assert.Null(KnowledgeSnapshot.TryRead(path, loadId));
        }

        await File.WriteAllBytesAsync(path, bytes[..^10]);
        Assert.Null(KnowledgeSnapshot.TryRead(path, loadId));
    }

    [Fact]
    public async Task Snapshot_holds_no_vectors()
    {
        var model = EmbeddingModels.Measured[0];
        var rows = await KnowledgeStore.ReadAsync(db.AppDataSource, model.Model);

        Assert.Throws<ArgumentException>(() => KnowledgeSnapshot.Write(TempPath(Guid.NewGuid()), Guid.NewGuid(), rows));
    }

    private static string TempPath(Guid loadId)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pastfix-snapshot-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, KnowledgeSnapshot.FileName(loadId));
    }
}
