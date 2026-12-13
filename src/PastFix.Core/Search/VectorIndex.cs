namespace PastFix.Core.Search;

/// <summary>
/// Ranks one client's documents by cosine similarity to a query. Compares the query with every document,
/// which is fast enough for hundreds of them. Like <see cref="Bm25Index{T}"/>, each client gets its own instances.
/// </summary>
public sealed class VectorIndex(int dimensions)
{
    private readonly List<(string Id, float[] Vector)> _documents = [];

    /// <summary>Adds a document. The ID only decides the order of equally similar documents.</summary>
    public void Add(string id, float[] vector) => _documents.Add((id, Normalize(vector)));

    /// <summary>Positions of all documents, in the order they were added, ranked best match first. Ties go to the lower ID.</summary>
    public IReadOnlyList<int> Rank(float[] query)
    {
        var normalized = Normalize(query);
        return _documents
            .Select((document, position) => (document.Id, Position: position, Similarity: Dot(normalized, document.Vector)))
            .OrderByDescending(d => d.Similarity)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .Select(d => d.Position)
            .ToList();
    }

    /// <summary>Scales a vector to length 1, so that the dot product of two vectors is their cosine similarity.</summary>
    private float[] Normalize(float[] vector)
    {
        if (vector.Length != dimensions)
        {
            throw new ArgumentException($"Expected a vector with {dimensions} dimensions but got {vector.Length}.");
        }

        var length = Math.Sqrt(Dot(vector, vector));
        if (!double.IsFinite(length) || length == 0)
        {
            throw new ArgumentException("The vector has no direction: it is all zeros or contains an invalid number.");
        }

        return Array.ConvertAll(vector, v => (float)(v / length));
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += (double)a[i] * b[i];
        }

        return sum;
    }
}
