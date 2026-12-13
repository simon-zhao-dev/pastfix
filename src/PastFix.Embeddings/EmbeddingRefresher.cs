using Microsoft.Extensions.AI;
using PastFix.Core;
using PastFix.Core.Loading;
using PastFix.Core.Search;

namespace PastFix.Embeddings;

public enum RefreshMode
{
    /// <summary>Embed only texts without a stored vector.</summary>
    Normal,

    /// <summary>Report what would be embedded; send and write nothing.</summary>
    DryRun,

    /// <summary>Ignore stored vectors and embed everything again.</summary>
    All
}

public sealed record RefreshReport(string Path, int Reused, int Embedded, int Removed, long InputTokens, decimal Cost)
{
    public bool Changed => Embedded > 0 || Removed > 0;
}

/// <summary>
/// Brings one embeddings file up to date with its items. Vectors are found by a hash of their text, so unchanged
/// texts are never sent again and a changed text is a one-line diff. The header's prefix is added to each text when
/// it is sent, but the hash is always of the text alone, as the loader expects.
/// </summary>
public sealed class EmbeddingRefresher(IEmbeddingGenerator<string, Embedding<float>> generator, int batchSize = 64)
{
    public async Task<RefreshReport> RefreshAsync(
        string cachePath,
        EmbeddingCacheHeader header,
        IReadOnlyList<EmbeddingItem> items,
        RefreshMode mode,
        CancellationToken cancellationToken = default)
    {
        var existing = mode == RefreshMode.All ? null : ReadReusable(cachePath, header);
        var stored = existing?.Entries.ToDictionary(e => e.Hash, e => e.Vector, StringComparer.Ordinal)
            ?? new Dictionary<string, float[]>(StringComparer.Ordinal);
        var oldCount = File.Exists(cachePath) ? CountLines(cachePath) : 0;

        // One vector per distinct text, as the file stores them.
        var distinct = items.DistinctBy(EmbeddingCache.HashOf).ToList();
        var hashes = distinct.Select(EmbeddingCache.HashOf).ToHashSet(StringComparer.Ordinal);
        var missing = distinct.Where(item => !stored.ContainsKey(EmbeddingCache.HashOf(item))).ToList();
        var reused = distinct.Count - missing.Count;
        var removed = existing is null ? oldCount : stored.Keys.Count(hash => !hashes.Contains(hash));

        if (mode == RefreshMode.DryRun)
        {
            return new RefreshReport(cachePath, reused, missing.Count, removed, 0, 0);
        }

        long tokens = 0;
        decimal cost = 0;
        foreach (var batch in missing.Chunk(batchSize))
        {
            var result = await generator.GenerateAsync(
                batch.Select(item => header.Prefix + item.Text), cancellationToken: cancellationToken);
            if (result.Count != batch.Length)
            {
                throw new OpenRouterException($"Asked for {batch.Length} vectors and got {result.Count}.");
            }

            for (var i = 0; i < batch.Length; i++)
            {
                stored[EmbeddingCache.HashOf(batch[i])] = result[i].Vector.ToArray();
            }

            tokens += result.Usage?.InputTokenCount ?? 0;
            cost += result.AdditionalProperties?.TryGetValue("cost", out var c) == true && c is decimal d ? d : 0;
        }

        var report = new RefreshReport(cachePath, reused, missing.Count, removed, tokens, cost);
        if (report.Changed || existing is null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(cachePath))!);
            EmbeddingCache.Write(cachePath, header, items.Select(item => (item, stored[EmbeddingCache.HashOf(item)])));
        }

        return report;
    }

    /// <summary>
    /// Re-embeds a few stored texts and stops if any vector has moved. A model name can be pointed at new weights
    /// without notice, and mixing vectors from two versions would quietly spoil the ranking.
    /// </summary>
    public async Task CheckCanaryAsync(
        IReadOnlyList<CanarySample> samples, double minimumCosine = 0.999, CancellationToken cancellationToken = default)
    {
        foreach (var sample in samples)
        {
            var result = await generator.GenerateAsync([sample.Prefix + sample.Item.Text], cancellationToken: cancellationToken);
            var similarity = Cosine(result[0].Vector.Span, sample.Stored);
            if (similarity < minimumCosine)
            {
                throw new InvalidOperationException(
                    $"The model behind this name has changed: '{sample.Item.Id}' now has cosine {similarity:0.0000} to its stored "
                    + $"vector (minimum {minimumCosine}). Stored and new vectors can't be mixed; run embed with --all.");
            }
        }
    }

    private static EmbeddingCache? ReadReusable(string path, EmbeddingCacheHeader header)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var cache = EmbeddingCache.Read(path);
            return cache.Header == header ? cache : null;
        }
        catch (EmbeddingCacheException)
        {
            // A damaged file has nothing trustworthy to reuse; it is rebuilt from scratch.
            return null;
        }
    }

    private static int CountLines(string path) => Math.Max(0, File.ReadLines(path).Count(line => line.Length > 0) - 1);

    private static double Cosine(ReadOnlySpan<float> a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return double.NegativeInfinity;
        }

        double dot = 0, lengthA = 0, lengthB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            lengthA += (double)a[i] * a[i];
            lengthB += (double)b[i] * b[i];
        }

        return dot / Math.Sqrt(lengthA * lengthB);
    }
}

/// <summary>A stored vector to compare with a fresh one, and the prefix its text was sent with.</summary>
public sealed record CanarySample(EmbeddingItem Item, string Prefix, float[] Stored);
