using System.Text;
using System.Text.RegularExpressions;

namespace PastFix.Assistant;

/// <summary>
/// Removes another client's ticket IDs from answer prose (M3). It runs on the text that <see cref="CitationFilter"/>
/// lets through, after it: the filter, frozen with the M2 evaluation, only checks IDs inside brackets, so an ID written
/// as plain prose ("the fix is in ticket HL-2302") reaches the answer text. A token is the longest run of letters,
/// digits and hyphens; one that is ticket-shaped as a whole (2 to 4 letters, a hyphen, 3 to 6 digits), whose prefix
/// belongs to another client and that was not sent for this answer is replaced with <see cref="Replacement"/> and
/// counted. Everything else passes as it is: this client's IDs, sent or not, and ID-shaped tokens whose prefix no client
/// uses (a profile name like BSD-2026). Citation events don't pass through here; only text does.
/// </summary>
/// <remarks>
/// It reads one character at a time, so the result never depends on how the text was split into deltas. A trailing
/// token of at most 11 characters (the longest ticket ID) is held until the next character that can't be part of it,
/// or <see cref="Complete"/>; a longer token can't be a ticket ID and is released at once. Prefixes come from the data
/// at startup (<c>KnowledgeBase.ForeignTicketPrefixes</c>): prefixes only, never another client's IDs or content.
/// </remarks>
public sealed partial class ForeignIdGuard
{
    public const string Replacement = "(ID removed)";

    // 4 letters, a hyphen and 6 digits.
    private const int MaxIdLength = 11;

    private readonly HashSet<string> _foreignPrefixes;
    private readonly HashSet<string> _sent;
    private readonly StringBuilder _token = new();
    private bool _longToken;

    /// <param name="foreignPrefixes">The ticket ID prefixes of every other client.</param>
    /// <param name="sentIds">The IDs of the sources sent for this answer.</param>
    public ForeignIdGuard(IEnumerable<string> foreignPrefixes, IEnumerable<string> sentIds)
    {
        _foreignPrefixes = new HashSet<string>(foreignPrefixes, StringComparer.OrdinalIgnoreCase);
        _sent = new HashSet<string>(sentIds, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>How many IDs were replaced.</summary>
    public int RemovedCount { get; private set; }

    /// <summary>The text that can be shown now; a trailing partial token is held back.</summary>
    public string Push(string text)
    {
        var output = new StringBuilder();
        foreach (var c in text)
        {
            if (!IsTokenChar(c))
            {
                EndToken(output);
                output.Append(c);
            }
            else if (_longToken)
            {
                output.Append(c);
            }
            else
            {
                _token.Append(c);
                if (_token.Length > MaxIdLength)
                {
                    output.Append(_token);
                    _token.Clear();
                    _longToken = true;
                }
            }
        }

        return output.ToString();
    }

    /// <summary>Call once at the end: releases the held token, checked.</summary>
    public string Complete()
    {
        var output = new StringBuilder();
        EndToken(output);
        return output.ToString();
    }

    private void EndToken(StringBuilder output)
    {
        _longToken = false;
        if (_token.Length == 0) return;

        var token = _token.ToString();
        _token.Clear();
        var match = TicketId().Match(token);
        if (match.Success && _foreignPrefixes.Contains(match.Groups[1].Value) && !_sent.Contains(token))
        {
            RemovedCount++;
            output.Append(Replacement);
            return;
        }

        output.Append(token);
    }

    private static bool IsTokenChar(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-';

    [GeneratedRegex("^([A-Za-z]{2,4})-[0-9]{3,6}$")]
    private static partial Regex TicketId();
}
