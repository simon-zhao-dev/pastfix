using System.Text;

namespace PastFix.Assistant;

/// <summary>
/// Removes another client's ticket IDs from answer prose (M3). It runs on the text that <see cref="CitationFilter"/>
/// lets through, after it: the filter, frozen with the M2 evaluation, only checks IDs inside brackets, so an ID written
/// as plain prose ("the fix is in ticket HL-2302") reaches the answer text.
/// <list type="bullet">
/// <item>A token is the longest run of letters, digits and hyphens; its parts are what the hyphens separate.</item>
/// <item>A foreign ID is two parts in a row: a prefix of another client (2 to 4 letters) and 3 to 6 digits, that was
/// not sent for this answer.</item>
/// <item>A token that is a foreign ID, whole, is replaced with <see cref="Replacement"/>.</item>
/// <item>A foreign ID joined to other parts by hyphens is removed with one joining hyphen: <c>HL-2302-related</c>
/// becomes <c>related</c>, and <c>see-HL-2302</c> becomes <c>see</c>.</item>
/// </list>
/// Each removal is counted. Everything else passes as it is: this client's IDs, sent or not, ID-shaped tokens whose
/// prefix no client uses (a profile name like BSD-2026), and an ID glued to other letters or digits (<c>0xHL-2302</c>).
/// Citation events don't pass through here; only text does.
/// </summary>
/// <remarks>
/// It reads one character at a time and decides the same way whatever the deltas were, so the result never depends on
/// how the text was split. It holds at most 12 characters (a joining hyphen and the longest ticket ID): a possible
/// prefix and the part after it. A part longer than 6 characters can't be either half of an ID, so it is released at
/// once. Prefixes come from the data at startup (<c>KnowledgeBase.ForeignTicketPrefixes</c>): prefixes only, never
/// another client's IDs or content.
/// </remarks>
public sealed class ForeignIdGuard
{
    public const string Replacement = "(ID removed)";

    // The longest half of a ticket ID: 6 digits.
    private const int MaxPart = 6;

    private readonly HashSet<string> _foreignPrefixes;
    private readonly HashSet<string> _sent;
    private readonly StringBuilder _part = new();

    // The part being read: what was held before it ("" or a joining "-"), whether it starts the token, and whether it
    // is already too long to matter (then it is written straight out).
    private string _lead = "";
    private bool _partAtStart = true;
    private bool _longPart;

    // A held foreign prefix, with what was held before it; the hyphen after it is held too (it is the current part's lead).
    private string? _prefix;
    private string _prefixLead = "";
    private bool _prefixAtStart;

    /// <param name="foreignPrefixes">The ticket ID prefixes of every other client.</param>
    /// <param name="sentIds">The IDs of the sources sent for this answer.</param>
    public ForeignIdGuard(IEnumerable<string> foreignPrefixes, IEnumerable<string> sentIds)
    {
        _foreignPrefixes = new HashSet<string>(foreignPrefixes, StringComparer.OrdinalIgnoreCase);
        _sent = new HashSet<string>(sentIds, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How many IDs were removed.</summary>
    public int RemovedCount { get; private set; }

    /// <summary>The text that can be shown now; what could still be part of a foreign ID is held back.</summary>
    public string Push(string text)
    {
        var output = new StringBuilder();
        foreach (var c in text)
        {
            if (c == '-')
            {
                EndPart(output, endedByHyphen: true);
            }
            else if (!IsIdChar(c))
            {
                EndPart(output, endedByHyphen: false);
                output.Append(c);
            }
            else if (_longPart)
            {
                output.Append(c);
            }
            else
            {
                _part.Append(c);
                if (_part.Length > MaxPart)
                {
                    // Neither half of an ID: release everything held, then write the rest of this part straight out.
                    if (_prefix is not null)
                    {
                        output.Append(_prefixLead).Append(_prefix).Append('-');
                        _prefix = null;
                    }
                    else
                    {
                        output.Append(_lead);
                    }

                    output.Append(_part);
                    _part.Clear();
                    _longPart = true;
                }
            }
        }

        return output.ToString();
    }

    /// <summary>Call once at the end: releases what is held, checked.</summary>
    public string Complete()
    {
        var output = new StringBuilder();
        EndPart(output, endedByHyphen: false);
        return output.ToString();
    }

    // A part ends at a hyphen, or with its token (endedByHyphen false).
    private void EndPart(StringBuilder output, bool endedByHyphen)
    {
        var part = _part.ToString();
        _part.Clear();

        if (_longPart)
        {
            _longPart = false;
            Next(endedByHyphen, "-");
            return;
        }

        var lead = _lead;
        var atStart = _partAtStart;
        if (_prefix is not null)
        {
            var prefix = _prefix;
            _prefix = null;
            if (IsIdNumber(part) && !_sent.Contains($"{prefix}-{part}"))
            {
                RemovedCount++;
                if (_prefixAtStart && !endedByHyphen)
                {
                    output.Append(Replacement); // the whole token
                }
                else if (endedByHyphen)
                {
                    output.Append(_prefixLead); // the hyphen after the ID goes with it
                }

                // Else the ID ends the token and the hyphen before it goes with it.
                Next(endedByHyphen, "");
                return;
            }

            output.Append(_prefixLead).Append(prefix);
            lead = "-";
            atStart = false;
        }

        if (endedByHyphen && IsPrefix(part))
        {
            _prefix = part;
            _prefixLead = lead;
            _prefixAtStart = atStart;
            Next(endedByHyphen: true, "");
            return;
        }

        output.Append(lead).Append(part);
        Next(endedByHyphen, "-");
    }

    // The next part follows a hyphen (held as its lead, unless it was removed or belongs to a held prefix), or a new
    // token starts.
    private void Next(bool endedByHyphen, string lead)
    {
        _lead = endedByHyphen ? lead : "";
        _partAtStart = !endedByHyphen;
        if (!endedByHyphen) _prefix = null;
    }

    private bool IsPrefix(string part) =>
        part.Length is >= 2 and <= 4 && part.All(char.IsAsciiLetter) && _foreignPrefixes.Contains(part);

    private static bool IsIdNumber(string part) => part.Length is >= 3 and <= MaxPart && part.All(char.IsAsciiDigit);

    private static bool IsIdChar(char c) => char.IsAsciiLetterOrDigit(c);
}
