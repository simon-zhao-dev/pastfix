using System.Text;
using System.Text.RegularExpressions;

namespace PastFix.Assistant;

/// <summary>What the filter hands on: text to show, or a source that was cited for the first time.</summary>
public abstract record FilterOutput
{
    /// <summary>Text for the answer, with valid citations rewritten and invalid ones removed.</summary>
    public sealed record Text(string Value) : FilterOutput;

    /// <summary>A valid source ID (in the casing it was sent in), emitted once per ID, right after the text that cited it.</summary>
    public sealed record Cited(string Id) : FilterOutput;
}

/// <summary>
/// Checks the citations in a model's answer as it streams. A bracket whose content is only ticket IDs or
/// <c>runbook#section</c> IDs (separated by <c>,</c> or <c>;</c>) is a citation: IDs that were sent for this answer are
/// kept in canonical form (<c>[dc-1042]</c> becomes <c>[DC-1042]</c>), the rest are removed and counted, and nothing
/// about them reaches the browser. <c>[NO_ANSWER]</c> is the refusal marker: it sets <see cref="Refused"/> and is
/// removed. Every other bracket (<c>[Ctrl+Alt+Del]</c>) is ordinary text.
/// </summary>
/// <remarks>
/// It reads one character at a time, so the result never depends on how the text was split into deltas; feeding the
/// stored raw text through it again gives the same citations. Text from an unmatched <c>[</c> is held until the
/// bracket closes, a line break arrives, another <c>[</c> starts, or 80 characters pass; then it is released as text.
/// A removed citation leaves the text around it as it was (a doubled space is possible).
/// </remarks>
public sealed class CitationFilter
{
    public const string RefusalMarker = "NO_ANSWER";
    private const int MaxHeld = 80;

    private static readonly Regex TicketId = new(@"^[A-Za-z]{2,4}-\d{3,6}$", RegexOptions.Compiled);
    private static readonly Regex RunbookId = new(@"^[A-Za-z0-9-]+#[A-Za-z0-9-]+$", RegexOptions.Compiled);

    private readonly Dictionary<string, string> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly List<string> _raw = [];
    private readonly List<string> _valid = [];
    private readonly StringBuilder _held = new();
    private readonly StringBuilder _filtered = new();

    public CitationFilter(IReadOnlyCollection<string> sentIds)
    {
        foreach (var id in sentIds) _sent.TryAdd(id, id);
    }

    /// <summary>The raw model text had <c>[NO_ANSWER]</c> in it.</summary>
    public bool Refused { get; private set; }

    /// <summary>How many citation-shaped IDs were removed because they were not among the IDs sent.</summary>
    public int DroppedCount { get; private set; }

    /// <summary>Every citation-shaped ID in order of appearance, as the model wrote it (valid or not).</summary>
    public IReadOnlyList<string> RawCitations => _raw;

    /// <summary>The valid IDs in canonical form, distinct, in order of first appearance.</summary>
    public IReadOnlyList<string> ValidCitations => _valid;

    /// <summary>All the text emitted so far (what the technician sees).</summary>
    public string FilteredText => _filtered.ToString();

    public IEnumerable<FilterOutput> Push(string delta)
    {
        var outputs = new List<FilterOutput>();
        var text = new StringBuilder();
        foreach (var c in delta) Step(c, text, outputs);
        Flush(text, outputs);
        return outputs;
    }

    /// <summary>Call once at the end: an unclosed bracket is released as text.</summary>
    public IEnumerable<FilterOutput> Complete()
    {
        var outputs = new List<FilterOutput>();
        var text = new StringBuilder();
        Release(text);
        Flush(text, outputs);
        return outputs;
    }

    private void Step(char c, StringBuilder text, List<FilterOutput> outputs)
    {
        if (_held.Length == 0)
        {
            if (c == '[') _held.Append(c);
            else text.Append(c);
            return;
        }

        switch (c)
        {
            case ']':
                _held.Append(c);
                Resolve(text, outputs);
                break;
            case '[':
                Release(text);
                _held.Append(c);
                break;
            case '\n':
                Release(text);
                text.Append(c);
                break;
            default:
                _held.Append(c);
                if (_held.Length >= MaxHeld) Release(text);
                break;
        }
    }

    private void Release(StringBuilder text)
    {
        text.Append(_held);
        _held.Clear();
    }

    private void Resolve(StringBuilder text, List<FilterOutput> outputs)
    {
        var bracket = _held.ToString();
        _held.Clear();
        var content = bracket[1..^1];

        if (content.Trim().Equals(RefusalMarker, StringComparison.OrdinalIgnoreCase))
        {
            Refused = true;
            return;
        }

        var tokens = content.Split(',', ';').Select(t => t.Trim()).ToList();
        if (!tokens.All(t => TicketId.IsMatch(t) || RunbookId.IsMatch(t)))
        {
            text.Append(bracket);
            return;
        }

        var inBracket = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in tokens)
        {
            _raw.Add(token);
            if (!_sent.TryGetValue(token, out var canonical))
            {
                DroppedCount++;
                continue;
            }
            if (!inBracket.Add(canonical)) continue;

            text.Append('[').Append(canonical).Append(']');
            if (_emitted.Add(canonical))
            {
                _valid.Add(canonical);
                Flush(text, outputs);
                outputs.Add(new FilterOutput.Cited(canonical));
            }
        }
    }

    private void Flush(StringBuilder text, List<FilterOutput> outputs)
    {
        if (text.Length == 0) return;
        var value = text.ToString();
        text.Clear();
        _filtered.Append(value);
        outputs.Add(new FilterOutput.Text(value));
    }
}
