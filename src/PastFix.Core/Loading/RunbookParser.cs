using System.Text;

namespace PastFix.Core.Loading;

/// <summary>
/// Parses a runbook Markdown file: simple "key: value" front matter between --- lines,
/// then one section per "## " heading. Text before the first "## " becomes "Overview".
/// </summary>
public static class RunbookParser
{
    public static Runbook Parse(string content, string clientId, string relativePath)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            for (i = 1; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Trim() == "---")
                {
                    i++;
                    break;
                }

                var colon = line.IndexOf(':');
                if (colon > 0)
                {
                    meta[line[..colon].Trim()] = line[(colon + 1)..].Trim().Trim('"', '\'');
                }
            }
        }

        var fileId = Path.GetFileNameWithoutExtension(relativePath);
        var id = meta.TryGetValue("id", out var metaId) && metaId.Length > 0 ? metaId : fileId;
        var title = meta.TryGetValue("title", out var metaTitle) && metaTitle.Length > 0 ? metaTitle : fileId;
        var tags = ParseList(meta.GetValueOrDefault("tags"));
        var updated = meta.GetValueOrDefault("updated");

        var sections = new List<RunbookSection>();
        var heading = "Overview";
        var body = new StringBuilder();

        for (; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                AddSection(sections, heading, body);
                heading = line[3..].Trim();
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                if (!meta.ContainsKey("title"))
                {
                    title = line[2..].Trim();
                }

                continue;
            }

            body.AppendLine(line);
        }

        AddSection(sections, heading, body);

        return new Runbook(id, clientId, title, tags, updated, relativePath.Replace('\\', '/'), sections);
    }

    public static string Slugify(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }

        return sb.ToString().Trim('-');
    }

    private static void AddSection(List<RunbookSection> sections, string heading, StringBuilder body)
    {
        var text = body.ToString().Trim();
        body.Clear();
        if (text.Length > 0)
        {
            sections.Add(new RunbookSection(heading, Slugify(heading), text));
        }
    }

    private static IReadOnlyList<string> ParseList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return value.Trim().TrimStart('[').TrimEnd(']')
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Trim('"', '\''))
            .Where(t => t.Length > 0)
            .ToList();
    }
}
