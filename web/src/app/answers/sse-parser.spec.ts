import { parseSse, type SseMessage } from './sse-parser';

const enc = new TextEncoder();

async function* chunked(...parts: (string | Uint8Array)[]): AsyncGenerator<Uint8Array> {
  for (const part of parts) {
    yield typeof part === 'string' ? enc.encode(part) : part;
  }
}

async function collect(chunks: AsyncIterable<Uint8Array>): Promise<SseMessage[]> {
  const out: SseMessage[] = [];
  for await (const message of parseSse(chunks)) {
    out.push(message);
  }
  return out;
}

describe('parseSse', () => {
  it('parses one event however the bytes are split', async () => {
    const bytes = enc.encode('event: delta\ndata: {"text":"hi"}\n\n');
    for (let cut = 0; cut <= bytes.length; cut++) {
      const messages = await collect(chunked(bytes.slice(0, cut), bytes.slice(cut)));
      expect(messages, `cut at ${cut}`).toEqual([{ event: 'delta', data: '{"text":"hi"}' }]);
    }
  });

  it('decodes a multi-byte character split across chunks', async () => {
    const bytes = enc.encode('data: café \u{1F600}\n\n');
    for (let cut = 0; cut <= bytes.length; cut++) {
      const messages = await collect(chunked(bytes.slice(0, cut), bytes.slice(cut)));
      expect(messages[0].data, `cut at ${cut}`).toBe('café \u{1F600}');
    }
  });

  it('accepts \\n, \\r\\n and \\r line endings, even when \\r\\n is split', async () => {
    for (const eol of ['\n', '\r\n', '\r']) {
      const messages = await collect(chunked(`event: a${eol}data: 1${eol}${eol}event: b${eol}data: 2${eol}${eol}`));
      expect(messages).toEqual([
        { event: 'a', data: '1' },
        { event: 'b', data: '2' },
      ]);
    }
    const split = await collect(chunked('event: a\r', '\ndata: 1\r', '\n\r', '\n'));
    expect(split).toEqual([{ event: 'a', data: '1' }]);
  });

  it('joins multi-line data with a newline', async () => {
    expect(await collect(chunked('data: one\ndata: two\ndata:\n\n'))).toEqual([{ event: 'message', data: 'one\ntwo\n' }]);
  });

  it('dispatches an empty data line but not an event with no data field', async () => {
    expect(await collect(chunked('data:\n\n'))).toEqual([{ event: 'message', data: '' }]);
    expect(await collect(chunked('event: x\nid: 1\n\n'))).toEqual([]);
  });

  it('ignores comments and unknown fields', async () => {
    const messages = await collect(chunked(': keep-alive\nid: 7\nretry: 100\nfoo: bar\nevent: x\ndata: y\n\n'));
    expect(messages).toEqual([{ event: 'x', data: 'y' }]);
  });

  it('drops a final event without its blank line', async () => {
    expect(await collect(chunked('data: 1\n\ndata: 2\n'))).toEqual([{ event: 'message', data: '1' }]);
  });

  it('does not dispatch an event with no data', async () => {
    expect(await collect(chunked('event: x\n\ndata: 1\n\n'))).toEqual([{ event: 'message', data: '1' }]);
  });
});
