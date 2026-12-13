using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PastFix.Core.Search;

namespace PastFix.Core.Loading;

/// <summary>
/// The first line of a cache file: how its vectors were made. <paramref name="Digest"/> identifies the exact model
/// version, because a model name can be moved to a new version.
/// </summary>
public sealed record EmbeddingCacheHeader(string Model, string? Digest, int Dimensions, string Prefix)
{
    public static EmbeddingCacheHeader ForDocuments(EmbeddingModel model, string? digest) =>
        new(model.Name, digest, model.Dimensions, model.DocumentPrefix);

    public static EmbeddingCacheHeader ForQueries(EmbeddingModel model, string? digest) =>
        new(model.Name, digest, model.Dimensions, model.QueryPrefix);
}

/// <summary>
/// Pre-computed vectors in a JSON Lines file: a header, then one line per text. Vectors are found by a hash of
/// the text they were made from, so a vector can never be used for text that has changed since.
/// A file that doesn't match the data exactly is an error, never a reason to search without it.
/// </summary>
public sealed class EmbeddingCache
{
    /// <summary>Updates the repo's own data and golden questions. Other data folders need --DataPath.</summary>
    public const string RebuildCommand = "dotnet run --project src/PastFix.Cli -- embed";

    private const int MaxIdsInMessage = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private readonly Dictionary<string, (string Id, float[] Vector)> _entries;

    // Where the vectors came from and how to fix them, for error messages.
    private readonly string _source;
    private readonly string _fix;

    private EmbeddingCache(
        EmbeddingCacheHeader header, Dictionary<string, (string Id, float[] Vector)> entries, string source, string fix)
    {
        Header = header;
        _entries = entries;
        _source = source;
        _fix = fix;
    }

    public EmbeddingCacheHeader Header { get; }

    /// <summary>Every stored vector with the hash of the text it was made from, so it can be stored elsewhere.</summary>
    public IEnumerable<(string Id, string Hash, float[] Vector)> Entries =>
        _entries.Select(e => (e.Value.Id, e.Key, e.Value.Vector));

    /// <summary>
    /// Reads the file and checks that it holds exactly the vectors for <paramref name="items"/>, made the
    /// <paramref name="expected"/> way. A null digest in <paramref name="expected"/> means there is no live model
    /// to compare with, as in CI, and skips that one check.
    /// </summary>
    public static EmbeddingCache Load(
        string path,
        EmbeddingCacheHeader expected,
        IReadOnlyCollection<EmbeddingItem> items,
        string rebuildCommand = RebuildCommand)
    {
        var cache = Read(path, rebuildCommand);
        cache.Validate(expected, items);
        return cache;
    }

    /// <summary>
    /// Vectors stored somewhere other than a file, such as a database. <paramref name="source"/> says where, and
    /// <paramref name="fixCommand"/> what to run when they don't match the data. Check them with <see cref="Validate"/>.
    /// </summary>
    public static EmbeddingCache FromEntries(
        EmbeddingCacheHeader header,
        IEnumerable<(string Id, string Hash, float[] Vector)> entries,
        string source,
        string fixCommand)
    {
        var fix = $"To fix it, run: {fixCommand}";
        var byHash = new Dictionary<string, (string Id, float[] Vector)>(StringComparer.Ordinal);
        foreach (var (id, hash, vector) in entries)
        {
            if (vector.Length != header.Dimensions)
            {
                throw Error(source, "is damaged", [$"'{id}' has {vector.Length} dimensions instead of {header.Dimensions}."], fix);
            }

            byHash[hash] = (id, vector);
        }

        return new EmbeddingCache(header, byHash, source, fix);
    }

    /// <summary>
    /// Checks that this cache holds exactly the vectors for <paramref name="items"/>, made the
    /// <paramref name="expected"/> way. A null digest in <paramref name="expected"/> means there is no live model
    /// to compare with, as in CI, and skips that one check.
    /// </summary>
    public void Validate(EmbeddingCacheHeader expected, IReadOnlyCollection<EmbeddingItem> items)
    {
        var problems = CompareHeader(expected).ToList();
        if (problems.Count == 0)
        {
            problems.AddRange(CompareItems(items));
        }

        if (problems.Count > 0)
        {
            throw Error(_source, "is out of date", problems, _fix);
        }
    }

    /// <summary>Reads the file without comparing it with the data. Searching needs <see cref="Load"/> instead.</summary>
    public static EmbeddingCache Read(string path, string rebuildCommand = RebuildCommand)
    {
        if (!File.Exists(path))
        {
            throw Error(FileSource(path), "doesn't exist", [], FileFix(rebuildCommand));
        }

        var lines = File.ReadAllLines(path);
        var header = ReadLine<EmbeddingCacheHeader>(path, lines, 0, rebuildCommand);
        var entries = new Dictionary<string, (string Id, float[] Vector)>(StringComparer.Ordinal);
        for (var i = 1; i < lines.Length; i++)
        {
            var entry = ReadLine<Entry>(path, lines, i, rebuildCommand);
            if (entry.Vector.Length != header.Dimensions * sizeof(float))
            {
                throw Damaged(path, i, rebuildCommand);
            }

            entries[entry.Hash] = (entry.Id, ToFloats(entry.Vector));
        }

        return new EmbeddingCache(header, entries, FileSource(path), FileFix(rebuildCommand));
    }

    /// <summary>Writes one line per distinct text, in the order given, so a changed item is a one-line diff.</summary>
    public static void Write(
        string path, EmbeddingCacheHeader header, IEnumerable<(EmbeddingItem Item, float[] Vector)> vectors)
    {
        var lines = vectors
            .Select(v => new Entry(v.Item.Id, HashOf(v.Item), ToBytes(v.Vector)))
            .DistinctBy(entry => entry.Hash)
            .Select(entry => JsonSerializer.Serialize(entry, Json))
            .Prepend(JsonSerializer.Serialize(header, Json));

        File.WriteAllText(path, string.Join('\n', lines) + "\n");
    }

    /// <summary>The vector made from this item's text, or null if there isn't one.</summary>
    public float[]? FindVector(EmbeddingItem item) =>
        _entries.TryGetValue(HashOf(item), out var entry) ? entry.Vector : null;

    /// <summary>The vector made from this item's text. After <see cref="Load"/>, every item has one.</summary>
    public float[] VectorFor(EmbeddingItem item) =>
        FindVector(item) ?? throw new EmbeddingCacheException($"There is no stored vector for '{item.Id}'.");

    private IEnumerable<string> CompareHeader(EmbeddingCacheHeader expected)
    {
        (string Name, object? Actual, object? Expected)[] fields =
        [
            ("model", Header.Model, expected.Model),
            ("model version", Header.Digest, expected.Digest ?? Header.Digest),
            ("dimensions", Header.Dimensions, expected.Dimensions),
            ("prefix", Header.Prefix, expected.Prefix)
        ];

        return fields
            .Where(f => !Equals(f.Actual, f.Expected))
            .Select(f => $"Made with {f.Name} '{f.Actual}', but this search uses '{f.Expected}'.");
    }

    private IEnumerable<string> CompareItems(IReadOnlyCollection<EmbeddingItem> items)
    {
        var missing = items.Where(item => FindVector(item) is null).Select(item => item.Id).ToList();
        if (missing.Count > 0)
        {
            yield return $"Changed or new: {Shorten(missing)}";
        }

        // A changed item leaves its old vector behind. It's already listed above, so don't list it twice.
        var used = items.Select(HashOf).ToHashSet(StringComparer.Ordinal);
        var unused = _entries.Where(e => !used.Contains(e.Key)).Select(e => e.Value.Id).Except(missing).ToList();
        if (unused.Count > 0)
        {
            yield return $"No longer used: {Shorten(unused)}";
        }
    }

    private static string Shorten(List<string> ids) =>
        string.Join(", ", ids.Take(MaxIdsInMessage))
        + (ids.Count > MaxIdsInMessage ? $" and {ids.Count - MaxIdsInMessage} more" : "");

    /// <summary>The key a vector is stored under: a SHA-256 of the exact text it was made from.</summary>
    public static string HashOf(EmbeddingItem item) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(item.Text)));

    private static TLine ReadLine<TLine>(string path, string[] lines, int index, string rebuildCommand)
    {
        try
        {
            return JsonSerializer.Deserialize<TLine>(lines.ElementAtOrDefault(index) ?? "", Json)
                ?? throw Damaged(path, index, rebuildCommand);
        }
        catch (JsonException)
        {
            throw Damaged(path, index, rebuildCommand);
        }
    }

    private static EmbeddingCacheException Damaged(string path, int index, string rebuildCommand) =>
        Error(FileSource(path), $"is damaged at line {index + 1}", [], FileFix(rebuildCommand));

    private static string FileSource(string path) => $"embeddings file '{path}'";

    // The committed vectors are still made in msp-runbook-mcp; the embed command arrives with milestone 1's task 4.
    private static string FileFix(string rebuildCommand) =>
        $"To rebuild it, run this in the msp-runbook-mcp repo: {rebuildCommand}";

    private static EmbeddingCacheException Error(
        string source, string problem, IEnumerable<string> details, string fix) =>
        new(string.Join('\n', [$"The {source} {problem}.", .. details.Select(d => $"  {d}"), fix]));

    private static byte[] ToBytes(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), vector[i]);
        }

        return bytes;
    }

    private static float[] ToFloats(byte[] bytes)
    {
        var vector = new float[bytes.Length / sizeof(float)];
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(i * sizeof(float)));
        }

        return vector;
    }

    // System.Text.Json writes byte arrays as base64.
    private sealed record Entry(string Id, string Hash, byte[] Vector);
}
