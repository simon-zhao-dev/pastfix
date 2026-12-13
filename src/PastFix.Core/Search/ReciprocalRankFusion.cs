namespace PastFix.Core.Search;

/// <summary>
/// Merges two rankings by position instead of score, because BM25 scores and cosine similarities aren't on
/// the same scale. A document scores 1 / (k + rank) in each ranking it appears in, and the scores are added.
/// </summary>
public static class ReciprocalRankFusion
{
    /// <summary>
    /// Both rankings list document positions, best first. <paramref name="embeddingRanking"/> must contain every
    /// document; <paramref name="keywordRanking"/> only those that share a word with the query.
    /// Equal scores go to the better embedding rank.
    /// </summary>
    public static IReadOnlyList<(int Position, double Score)> Fuse(
        IReadOnlyList<int> keywordRanking,
        IReadOnlyList<int> embeddingRanking,
        int k)
    {
        var keywordScores = keywordRanking
            .Select((position, index) => (position, Score: Score(index, k)))
            .ToDictionary(r => r.position, r => r.Score);

        // OrderByDescending keeps the original order of equal scores, which here is the embedding order.
        return embeddingRanking
            .Select((position, index) =>
                (position, Score: keywordScores.GetValueOrDefault(position) + Score(index, k)))
            .OrderByDescending(r => r.Score)
            .ToList();
    }

    private static double Score(int index, int k) => 1.0 / (k + index + 1);
}
