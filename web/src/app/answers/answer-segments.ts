import type { SourceRef } from '../api/api-client';

export type Segment =
  | { kind: 'text'; text: string }
  | { kind: 'citation'; id: string; source: SourceRef };

const BRACKET = /\[([^[\]\s]+)\]/g;

/**
 * Splits answer text into plain text and citation chips. The server already removed invalid citations, but the
 * browser still draws a chip only for an `[ID]` that arrived in a `citation` event for this turn AND is one of the
 * turn's sources; any other bracket stays text. An open `[` at the end (mid-stream) stays text. Text is never
 * rendered as HTML.
 */
export function toSegments(text: string, citedIds: ReadonlySet<string>, sources: readonly SourceRef[]): Segment[] {
  const byId = new Map(sources.map((source) => [source.id, source]));
  const raw: Segment[] = [];
  let last = 0;
  for (const match of text.matchAll(BRACKET)) {
    const source = citedIds.has(match[1]) ? byId.get(match[1]) : undefined;
    if (!source) {
      continue;
    }
    pushText(raw, text.slice(last, match.index));
    raw.push({ kind: 'citation', id: source.id, source });
    last = match.index + match[0].length;
  }
  pushText(raw, text.slice(last));
  return collapseRepeats(raw).map((segment) => (segment.kind === 'text' ? { kind: 'text', text: tidyText(segment.text) } : segment));
}

/**
 * One chip per source per block. A block is a paragraph: text up to a blank line, so a numbered or bulleted list
 * is one block. A later chip for an ID already shown in the block is dropped and the text around it stays, so a
 * runbook cited after every step shows once. After a blank line the same ID gets a chip again.
 */
function collapseRepeats(segments: Segment[]): Segment[] {
  const shown = new Set<string>();
  const out: Segment[] = [];
  let dropped = false;
  for (const segment of segments) {
    if (segment.kind === 'citation') {
      if (shown.has(segment.id)) {
        dropped = true;
      } else {
        shown.add(segment.id);
        dropped = false;
        out.push(segment);
      }
      continue;
    }
    if (/\n[ \t]*\n/.test(segment.text)) {
      shown.clear();
    }
    out.push(dropped ? mendAfterDrop(out, segment.text, false) : segment);
    dropped = false;
  }
  if (dropped && out[out.length - 1]?.kind === 'text') {
    out.push(mendAfterDrop(out, '', true));
  }
  return out;
}

/**
 * Joins the text before a dropped chip and the text after it. The gap is closed only here: a space before a line
 * break, end of text or a word-ending . , ; : goes, and two spaces become one. Returns the (merged) text segment.
 */
function mendAfterDrop(out: Segment[], next: string, tail: boolean): Segment {
  const prev = out[out.length - 1];
  if (prev?.kind !== 'text') {
    return { kind: 'text', text: next };
  }
  out.pop();
  let before = prev.text;
  let after = next;
  // Only punctuation that ends a word (as in tidyText), a line break, or the end of the block's text. Text that
  // merely ends before another chip is not the end.
  const closes = tail ? /^[ \t]*(?:[.,;:](?=\s|$)|\r?\n|$)/ : /^[ \t]*(?:[.,;:](?=\s|$)|\r?\n)/;
  if (closes.test(after)) {
    before = before.replace(/[ \t]+$/, '');
    after = after.replace(/^[ \t]+/, '');
  } else if (/[ \t]$/.test(before)) {
    after = after.replace(/^[ \t]+/, '');
  }
  return { kind: 'text', text: before + after };
}

function pushText(segments: Segment[], text: string): void {
  if (text) {
    segments.push({ kind: 'text', text });
  }
}

/**
 * Removing a citation can leave "Fix it ." behind; close the gap before . and , (display only). Only when the
 * punctuation ends a word, so ".NET", ".env" and "v1 .2" stay as written.
 */
export function tidyText(text: string): string {
  return text.replace(/ +([.,])(?=\s|$)/g, '$1');
}
