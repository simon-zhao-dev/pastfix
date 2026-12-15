import type { SourceRef } from '../api/api-client';
import { tidyText, toSegments } from './answer-segments';

const ticket: SourceRef = { id: 'DC-1042', kind: 'ticket', title: 'Sync', ticketId: 'DC-1042' };
const runbook: SourceRef = {
  id: 'rb#quick',
  kind: 'runbook',
  title: 'Outlook',
  section: 'Quick',
  runbookId: 'rb',
};
const sources = [ticket, runbook];
const cited = new Set(['DC-1042', 'rb#quick']);

describe('toSegments', () => {
  it('keeps text and citations in order', () => {
    expect(toSegments('Reset it [DC-1042] then retry.', cited, sources)).toEqual([
      { kind: 'text', text: 'Reset it ' },
      { kind: 'citation', id: 'DC-1042', source: ticket },
      { kind: 'text', text: ' then retry.' },
    ]);
  });

  it('handles adjacent citations and citations at the start and end', () => {
    const segments = toSegments('[DC-1042][rb#quick] mid [DC-1042]', cited, sources);
    expect(segments.map((s) => s.kind)).toEqual(['citation', 'citation', 'text']); // the repeated DC-1042 in the same block shows once
  });

  it('leaves a trailing open bracket as text', () => {
    expect(toSegments('See [DC-10', cited, sources)).toEqual([
      { kind: 'text', text: 'See [DC-10' },
    ]);
  });

  it('draws a chip only for an ID that was cited AND is a source', () => {
    expect(toSegments('a [DC-1042]', new Set(), sources)).toEqual([
      { kind: 'text', text: 'a [DC-1042]' },
    ]);
    expect(toSegments('a [DC-9999]', new Set(['DC-9999']), sources)).toEqual([
      { kind: 'text', text: 'a [DC-9999]' },
    ]);
    expect(toSegments('a [note] b', cited, sources)).toEqual([
      { kind: 'text', text: 'a [note] b' },
    ]);
  });

  it('never turns markup into anything but text', () => {
    expect(toSegments('<img src=x onerror=1> [DC-1042]', cited, sources)[0]).toEqual({
      kind: 'text',
      text: '<img src=x onerror=1> ',
    });
  });

  it('closes the gap a removed citation left before punctuation', () => {
    expect(toSegments('Fix it .', cited, sources)).toEqual([{ kind: 'text', text: 'Fix it.' }]);
  });
});

describe('display tidying', () => {
  it('collapses spaces before . and ,', () => {
    expect(tidyText('Fix it , then go .')).toBe('Fix it, then go.');
  });

  it('leaves technical text alone', () => {
    for (const text of [
      'Install .NET runtime',
      'edit .env now',
      'add .gitignore',
      'upgrade to v1 .2 today',
    ]) {
      expect(tidyText(text)).toBe(text);
    }
    expect(tidyText('done , then')).toBe('done, then');
  });
});

describe('toSegments repeated chips', () => {
  const chips = (text: string, ids = cited) =>
    toSegments(text, ids, sources).filter((s) => s.kind === 'citation').length;

  it('keeps one chip for an ID cited after every step of a list', () => {
    const list =
      '1. Do a [rb#quick]\n2. Do b [rb#quick]\n3. c [rb#quick]\n4. d [rb#quick]\n5. e [rb#quick]';
    expect(chips(list)).toBe(1);
    const text = toSegments(list, cited, sources)
      .filter((s) => s.kind === 'text')
      .map((s) => (s as { text: string }).text)
      .join('');
    expect(text).toContain('5. e');
  });

  it('keeps chips for different IDs in the same block', () => {
    expect(chips('a [rb#quick] b [DC-1042] c [rb#quick]')).toBe(2);
  });

  it('keeps a chip again in a separate paragraph', () => {
    expect(chips('a [rb#quick]\n\nb [rb#quick]')).toBe(2);
  });
});

describe('toSegments spacing after a dropped repeat chip', () => {
  const texts = (text: string) =>
    toSegments(text, cited, sources)
      .filter((s) => s.kind === 'text')
      .map((s) => (s as { text: string }).text);

  it('closes the gap before punctuation', () => {
    expect(texts('Restart it [rb#quick]. Then sign in [rb#quick].')).toEqual(['Restart it ', '. Then sign in.']);
    expect(texts('a [rb#quick] b [rb#quick]; c [rb#quick]: d')).toEqual(['a ', ' b; c: d']);
  });

  it('does not leave a double space', () => {
    expect(texts('a [rb#quick] b [rb#quick] c')).toEqual(['a ', ' b c']);
  });

  it('drops the space before a line break when the chip ended the line', () => {
    expect(texts('1. a [rb#quick]\n2. b [rb#quick]\n3. c [rb#quick]')).toEqual(['1. a ', '\n2. b\n3. c']);
  });

  it('keeps technical text after a dropped chip as written', () => {
    expect(texts('see [rb#quick] x [rb#quick] .env')).toEqual(['see ', ' x .env']);
    expect(texts('a [rb#quick] b [rb#quick] .NET')).toEqual(['a ', ' b .NET']);
  });

  it('keeps a space before a kept chip that follows a dropped one', () => {
    const segments = toSegments('a [rb#quick] x [rb#quick] [DC-1042] c', cited, sources);
    expect(segments.map((s) => (s.kind === 'text' ? s.text : s.id))).toEqual(['a ', 'rb#quick', ' x ', 'DC-1042', ' c']);
    const gap = toSegments('[rb#quick] a [rb#quick] [DC-1042] c', cited, sources);
    expect(gap.map((s) => (s.kind === 'text' ? s.text : s.id))).toEqual(['rb#quick', ' a ', 'DC-1042', ' c']);
  });

  it('leaves spacing around kept chips and other text alone', () => {
    expect(texts('a  b [rb#quick] c  d')).toEqual(['a  b ', ' c  d']);
  });
});
