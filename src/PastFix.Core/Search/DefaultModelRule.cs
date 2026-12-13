namespace PastFix.Core.Search;

/// <summary>
/// Picks the API's default embedding model. Decided on Dec 13, 2026, before either model was run: the best hybrid
/// hit@1 on the original 39 golden questions wins; on a tie, the cheaper model wins. Nothing else breaks a tie.
/// </summary>
public static class DefaultModelRule
{
    public const int OriginalQuestionCount = 39;

    public static MeasuredModel Choose(IReadOnlyList<(MeasuredModel Model, int HybridHitAt1Original39)> results)
    {
        if (results.Count < 2)
        {
            throw new ArgumentException("The rule compares at least two models.", nameof(results));
        }

        foreach (var (model, hits) in results)
        {
            if (model.PricePerMillionTokens is null)
            {
                throw new ArgumentException(
                    $"'{model.Slug}' has no price because it runs locally, so it can't be the API's model.",
                    nameof(results));
            }

            ArgumentOutOfRangeException.ThrowIfNegative(hits);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(hits, OriginalQuestionCount);
        }

        var ranked = results
            .OrderByDescending(r => r.HybridHitAt1Original39)
            .ThenBy(r => r.Model.PricePerMillionTokens)
            .ToList();

        // The rule names no third tie-breaker, so don't invent one.
        if (ranked[0].HybridHitAt1Original39 == ranked[1].HybridHitAt1Original39
            && ranked[0].Model.PricePerMillionTokens == ranked[1].Model.PricePerMillionTokens)
        {
            throw new InvalidOperationException(
                $"'{ranked[0].Model.Slug}' and '{ranked[1].Model.Slug}' tie on hit@1 and price; the rule can't decide.");
        }

        return ranked[0].Model;
    }
}
