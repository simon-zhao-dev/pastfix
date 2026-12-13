using PastFix.Core;
using PastFix.Core.Search;

namespace PastFix.TestSupport;

/// <summary>Returns a fixed vector for every query and records the queries, so tests don't need a model.</summary>
public sealed class FakeEmbedder(params float[] vector) : IQueryEmbedder
{
    public List<string> Queries { get; } = [];

    public CancellationToken LastToken { get; private set; }

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken cancellationToken)
    {
        Queries.Add(text);
        LastToken = cancellationToken;
        return Task.FromResult(vector);
    }
}
