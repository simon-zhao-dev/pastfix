using PastFix.Core.Search;

namespace PastFix.Core.Tests;

/// <summary>
/// The milestone 1 embedding settings and the rule that picks the default model, fixed on Dec 13, 2026, before either
/// OpenRouter model was run. These must not change after results are seen; a change means a new, separately
/// registered run.
/// </summary>
public class PreregistrationTests
{
    [Fact]
    public void Milestone_1_settings_are_fixed()
    {
        var small = EmbeddingModels.OpenAiTextEmbedding3Small;
        Assert.Equal(new EmbeddingModel("openai/text-embedding-3-small", 1536, "", ""), small.Model);
        Assert.Equal("openai-text-embedding-3-small", small.Slug);
        Assert.Equal("openai/text-embedding-3-small@2024-01-25", small.VersionLabel);
        Assert.Equal(0.02m, small.PricePerMillionTokens);

        var qwen = EmbeddingModels.Qwen3Embedding8B;
        Assert.Equal("qwen/qwen3-embedding-8b", qwen.Model.Name);
        Assert.Equal(4096, qwen.Model.Dimensions);
        Assert.Equal("", qwen.Model.DocumentPrefix);
        Assert.Equal("qwen-qwen3-embedding-8b", qwen.Slug);
        Assert.Equal("qwen/qwen3-embedding-8b@deepinfra", qwen.VersionLabel);
        Assert.Equal(0.01m, qwen.PricePerMillionTokens);

        var nomic = EmbeddingModels.Nomic;
        Assert.Equal(EmbeddingModel.NomicEmbedText, nomic.Model);
        Assert.Equal("nomic-embed-text-v1.5", nomic.Slug);
        Assert.Equal("0a109f422b47e3a30ba2b10eca18548e944e8a23073ee3f3e947efcf3c45e59f", nomic.VersionLabel);
        Assert.Null(nomic.PricePerMillionTokens);

        Assert.Equal(new[] { nomic, small, qwen }, EmbeddingModels.Measured);
        Assert.Equal(new[] { small, qwen }, EmbeddingModels.OpenRouterCandidates);

        Assert.Equal(60, new HybridSearchOptions(new FakeEmbedder(), small.Model).RrfK);
    }

    [Fact]
    public void Qwen_query_instruction_is_the_model_cards_word_for_word()
    {
        // https://huggingface.co/Qwen/Qwen3-Embedding-8B: f'Instruct: {task_description}\nQuery:{query}' with
        // task = 'Given a web search query, retrieve relevant passages that answer the query'. No space after "Query:".
        Assert.Equal(
            "Instruct: Given a web search query, retrieve relevant passages that answer the query\nQuery:",
            EmbeddingModels.Qwen3Embedding8B.Model.QueryPrefix);
    }

    [Fact]
    public void Default_rule_picks_best_hybrid_hit_at_1()
    {
        var chosen = DefaultModelRule.Choose(
        [
            (EmbeddingModels.OpenAiTextEmbedding3Small, 37),
            (EmbeddingModels.Qwen3Embedding8B, 35)
        ]);

        Assert.Equal(EmbeddingModels.OpenAiTextEmbedding3Small, chosen);
    }

    [Fact]
    public void Default_rule_picks_cheaper_model_on_a_tie()
    {
        var chosen = DefaultModelRule.Choose(
        [
            (EmbeddingModels.OpenAiTextEmbedding3Small, 36),
            (EmbeddingModels.Qwen3Embedding8B, 36)
        ]);

        Assert.Equal(EmbeddingModels.Qwen3Embedding8B, chosen);
    }

    [Fact]
    public void Default_rule_rejects_nomic()
    {
        Assert.Throws<ArgumentException>(() => DefaultModelRule.Choose(
        [
            (EmbeddingModels.Nomic, 39),
            (EmbeddingModels.Qwen3Embedding8B, 30)
        ]));
    }

    [Fact]
    public void Default_rule_needs_two_models_and_valid_counts()
    {
        Assert.Throws<ArgumentException>(() => DefaultModelRule.Choose([(EmbeddingModels.Qwen3Embedding8B, 30)]));
        Assert.Throws<ArgumentOutOfRangeException>(() => DefaultModelRule.Choose(
        [
            (EmbeddingModels.OpenAiTextEmbedding3Small, 40),
            (EmbeddingModels.Qwen3Embedding8B, 30)
        ]));
    }

    [Fact]
    public void Default_rule_refuses_to_guess_when_hit_at_1_and_price_are_both_equal()
    {
        var samePrice = EmbeddingModels.Qwen3Embedding8B with { Slug = "other-model" };

        Assert.Throws<InvalidOperationException>(() => DefaultModelRule.Choose(
        [
            (EmbeddingModels.Qwen3Embedding8B, 36),
            (samePrice, 36)
        ]));
    }
}
