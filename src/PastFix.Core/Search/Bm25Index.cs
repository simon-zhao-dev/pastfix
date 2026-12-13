namespace PastFix.Core.Search;

/// <summary>
/// A small in-memory BM25 index. Each client gets its own instances, so a search
/// can only ever see one client's documents.
/// </summary>
public sealed class Bm25Index<T> : ISearchIndex<T>
{
    private const double K1 = 1.2;
    private const double B = 0.75;

    private readonly List<Document> _documents = [];
    private readonly Dictionary<string, int> _documentFrequency = new(StringComparer.Ordinal);
    private double _averageLength;

    public int Count => _documents.Count;

    public void Add(T item, string text)
    {
        var termFrequency = new Dictionary<string, int>(StringComparer.Ordinal);
        var length = 0;
        foreach (var term in Tokenizer.Tokenize(text))
        {
            termFrequency[term] = termFrequency.GetValueOrDefault(term) + 1;
            length++;
        }

        foreach (var term in termFrequency.Keys)
        {
            _documentFrequency[term] = _documentFrequency.GetValueOrDefault(term) + 1;
        }

        _documents.Add(new Document(item, termFrequency, length));
        _averageLength = _documents.Average(d => (double)d.Length);
    }

    /// <summary>Keyword search needs nothing from the network, so it finishes before returning.</summary>
    public Task<IReadOnlyList<(T Item, double Score)>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default) =>
        Task.FromResult(Search(query, maxResults));

    public IReadOnlyList<(T Item, double Score)> Search(string query, int maxResults)
    {
        var terms = Tokenizer.Tokenize(query).Distinct().ToList();
        if (terms.Count == 0 || _documents.Count == 0 || maxResults <= 0)
        {
            return [];
        }

        var n = _documents.Count;
        var results = new List<(T Item, double Score)>();

        foreach (var doc in _documents)
        {
            double score = 0;
            foreach (var term in terms)
            {
                if (!doc.TermFrequency.TryGetValue(term, out var tf))
                {
                    continue;
                }

                var df = _documentFrequency[term];
                var idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                var lengthNorm = _averageLength > 0 ? doc.Length / _averageLength : 1;
                score += idf * (tf * (K1 + 1)) / (tf + K1 * (1 - B + B * lengthNorm));
            }

            if (score > 0)
            {
                results.Add((doc.Item, Math.Round(score, 3)));
            }
        }

        return results
            .OrderByDescending(r => r.Score)
            .Take(maxResults)
            .ToList();
    }

    private sealed record Document(T Item, Dictionary<string, int> TermFrequency, int Length);
}
