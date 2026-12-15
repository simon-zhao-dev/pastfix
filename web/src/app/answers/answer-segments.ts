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
  return segments.filter((segment) => {
    if (segment.kind === 'text') {
      if (/\n[ \t]*\n/.test(segment.text)) {
        shown.clear();
      }
      return true;
    }
    return !shown.has(segment.id) && !!shown.add(segment.id);
  });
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
