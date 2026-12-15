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
  return raw.map((segment) => (segment.kind === 'text' ? { kind: 'text', text: tidyText(segment.text) } : segment));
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

/** The model's sentence in a refusal: the removed `[NO_ANSWER]` can leave leading whitespace. */
export function refusalSentence(text: string): string {
  return tidyText(text).trimStart();
}
