using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>Returns a fixed vector for every query and records the queries, so tests don't need a model.</summary>
public sealed class FakeEmbedder(params float[] vector) : IQueryEmbedder
{
    public List<string> Queries { get; } = [];

    public float[] EmbedQuery(string text)
    {
        Queries.Add(text);
        return vector;
    }
}
