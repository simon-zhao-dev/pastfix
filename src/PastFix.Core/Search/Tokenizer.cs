using System.Text;

namespace PastFix.Core.Search;

/// <summary>
/// Lowercases text, splits it into words, drops common words and applies a very light stemmer.
/// Simple on purpose: it knows no synonyms, which is the gap hybrid search covers.
/// </summary>
public static class Tokenizer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "and", "or", "of", "to", "in", "on", "for", "is", "it", "its", "we", "how",
        "did", "do", "does", "what", "which", "who", "with", "at", "by", "be", "this", "that", "from",
        "last", "time", "our", "my", "i", "you", "your", "they", "their", "was", "were", "are", "has",
        "have", "had", "can", "when", "where", "there", "use", "uses", "used", "client"
    };

    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var word = new StringBuilder();
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                word.Append(ch);
                continue;
            }

            if (word.Length > 0)
            {
                var token = Normalize(word.ToString());
                word.Clear();
                if (token is not null)
                {
                    yield return token;
                }
            }
        }

        if (word.Length > 0)
        {
            var token = Normalize(word.ToString());
            if (token is not null)
            {
                yield return token;
            }
        }
    }

    private static string? Normalize(string word)
    {
        if (StopWords.Contains(word))
        {
            return null;
        }

        return Stem(word);
    }

    /// <summary>Strips a few English suffixes so "syncing", "synced" and "syncs" all match "sync".</summary>
    public static string Stem(string word)
    {
        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal))
        {
            return word[..^3];
        }

        if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            return word[..^1];
        }

        return word;
    }
}
