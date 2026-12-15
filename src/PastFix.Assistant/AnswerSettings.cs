using PastFix.Core;

namespace PastFix.Assistant;

/// <summary>
/// Everything about an answer that is fixed before the first real run. Temperature 0 and a seed make answers
/// reproducible "mostly" (OpenRouter documents the seed as best-effort).
/// </summary>
public sealed record AnswerSettings
{
    public double Temperature { get; init; } = 0;

    public int Seed { get; init; } = 7;

    /// <summary>A ceiling, not a target: the prompt asks for at most 200 words.</summary>
    public int MaxOutputTokens { get; init; } = 600;

    public RetrievalLimits RetrievalLimits { get; init; } = new();

    public TimeSpan FirstTokenTimeout { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan TotalTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public static AnswerSettings Preregistered { get; } = new();
}
