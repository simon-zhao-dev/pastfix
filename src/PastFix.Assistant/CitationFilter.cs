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
/// removed, and so is a bracket that starts with it and goes on (<c>[NO_ANSWER: no runbook covers this]</c>,
/// <c>[NO ANSWER]</c>, <c>[no-answer see DC-1042]</c>). Every other bracket (<c>[Ctrl+Alt+Del]</c>) is ordinary text, except that any ID-shaped token in it that was
/// not sent is removed and counted too, so an unsent ID never reaches the text through a bracket that is not a citation.
/// IDs outside brackets are left alone: they are not citations.
/// </summary>
/// <remarks>
/// It reads one character at a time, so the result never depends on how the text was split into deltas; feeding the
/// stored raw text through it again gives the same citations. Text from an unmatched <c>[</c> is held until the
/// bracket closes, a line break arrives, another <c>[</c> starts, or 80 characters pass (600 for a bracket that opens
/// like the refusal marker); then it is released as text.
/// Only <see cref="FilterOutput.Cited"/> outputs are citations; the UI must create citation links only for IDs that
/// arrived as citation events. A sent ID inside a plain-text bracket stays as written and is not a citation.
/// A removed citation leaves the text around it as it was (a doubled space is possible).
/// </remarks>
public sealed class CitationFilter
{
    public const string RefusalMarker = "NO_ANSWER";
    private const int MaxHeld = 80;

    // A bracket that opens like the refusal marker may carry a sentence of explanation; it is held this long.
    private const int MaxHeldMarker = 600;

    private static readonly Regex TicketId = new(@"^[A-Za-z]{2,4}-[0-9]{3,6}$", RegexOptions.Compiled);
    private static readonly Regex TokenRun = new("[A-Za-z0-9#-]+", RegexOptions.Compiled);
    private static readonly Regex Marker = new(RefusalMarker, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // The refusal marker with something after it: "NO_ANSWER: the sources don't say" (any case), "NO ANSWER", "NO-ANSWER see
    // DC-1042". The space and hyphen spellings need upper case, so a quoted note like "[No answer from site contact]" stays text.
    private static readonly Regex MarkerVariant = new(@"^(?i:NO_ANSWER)\b|^NO[ \-]ANSWER\b", RegexOptions.Compiled);
    private static readonly Regex RunbookId = new(@"^[A-Za-z0-9-]+#[A-Za-z0-9-]+$", RegexOptions.Compiled);

    private readonly Dictionary<string, string> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly List<string> _raw = [];
    private readonly List<string> _valid = [];
    private readonly StringBuilder _held = new();
    private readonly StringBuilder _filtered = new();
    private readonly StringBuilder _run = new();
    private bool _overflow;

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
        if (_overflow)
        {
            EndRun(text);
            _overflow = false;
        }
        Release(text);
        Flush(text, outputs);
        return outputs;
    }

    private void Step(char c, StringBuilder text, List<FilterOutput> outputs)
    {
        if (_overflow)
        {
            StepOverflow(c, text);
            return;
        }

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
                if (_held.Length >= MaxHeld && (_held.Length >= MaxHeldMarker || !StartsLikeMarker())) StartOverflow(text);
                break;
        }
    }

    private bool StartsLikeMarker() => MarkerVariant.IsMatch(_held.ToString(1, _held.Length - 1).TrimStart());

    // Too long to be a citation. The rest of the bracket is plain text, still scrubbed token by token, so an ID
    // that straddles the limit is caught whole.
    private void StartOverflow(StringBuilder text)
    {
        var held = _held.ToString();
        _held.Clear();
        var cut = held.Length;
        while (cut > 0 && IsTokenChar(held[cut - 1])) cut--;
        text.Append(Scrub(held[..cut]));
        _run.Append(held[cut..]);
        _overflow = true;
    }

    private void StepOverflow(char c, StringBuilder text)
    {
        if (IsTokenChar(c))
        {
            _run.Append(c);
            return;
        }
        EndRun(text);
        if (c == '[')
        {
            _overflow = false;
            _held.Append(c);
            return;
        }
        text.Append(c);
        if (c == ']' || c == '\n') _overflow = false;
    }

    private void EndRun(StringBuilder text)
    {
        if (_run.Length == 0) return;
        text.Append(Scrub(_run.ToString()));
        _run.Clear();
    }

    private static bool IsTokenChar(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '#' or '-';

    private static bool IsIdShaped(string token) => TicketId.IsMatch(token) || RunbookId.IsMatch(token);

    // Plain text that is leaving a bracket: remove ID-shaped tokens that were not sent.
    private string Scrub(string plain) => TokenRun.Replace(plain, match =>
    {
        if (!IsIdShaped(match.Value) || _sent.ContainsKey(match.Value)) return match.Value;
        _raw.Add(match.Value);
        DroppedCount++;
        return "";
    });

    private void Release(StringBuilder text)
    {
        text.Append(Scrub(_held.ToString()));
        _held.Clear();
    }

    private void Resolve(StringBuilder text, List<FilterOutput> outputs)
    {
        var bracket = _held.ToString();
        _held.Clear();
        var content = bracket[1..^1];

        // A bracket that opens with the marker and goes on ("[NO_ANSWER: the sources don't say]") is the marker, whole.
        if (MarkerVariant.IsMatch(content.Trim()) && !content.Split(',', ';').Any(t => t.Trim().Equals(RefusalMarker, StringComparison.OrdinalIgnoreCase)))
        {
            Refused = true;
            return;
        }

        var tokens = content.Split(',', ';').Select(t => t.Trim()).ToList();
        if (tokens.RemoveAll(t => t.Equals(RefusalMarker, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Refused = true;
            bracket = Marker.Replace(bracket, "");
            if (tokens.Count == 0) return;
        }

        if (!tokens.All(IsIdShaped))
        {
            text.Append(Scrub(bracket));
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
