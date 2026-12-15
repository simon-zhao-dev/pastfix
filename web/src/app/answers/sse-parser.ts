export interface SseMessage {
  event: string;
  data: string;
}

/**
 * Server-sent events as a pure function over byte chunks, following the SSE spec's line rules. Written by hand
 * because `EventSource` can't POST, can't read a failed response, and retries on its own (plan 4.1).
 * Bytes are decoded across chunk boundaries; `\n`, `\r\n` and `\r` end lines; `data:` lines join with `\n`;
 * comments and unknown fields are ignored; a blank line dispatches. An event still open when the stream ends is
 * dropped, as the spec says.
 */
export async function* parseSse(chunks: AsyncIterable<Uint8Array>): AsyncGenerator<SseMessage> {
  const decoder = new TextDecoder('utf-8');
  let buffer = '';
  let event = '';
  let data: string[] = [];

  function* line(text: string): Generator<SseMessage> {
    if (text === '') {
      if (data.length > 0) {
        yield { event: event || 'message', data: data.join('\n') };
      }
      event = '';
      data = [];
      return;
    }
    if (text.startsWith(':')) {
      return;
    }
    const colon = text.indexOf(':');
    const field = colon < 0 ? text : text.slice(0, colon);
    let value = colon < 0 ? '' : text.slice(colon + 1);
    if (value.startsWith(' ')) {
      value = value.slice(1);
    }
    if (field === 'event') {
      event = value;
    } else if (field === 'data') {
      data.push(value);
    }
  }

  for await (const chunk of chunks) {
    buffer += decoder.decode(chunk, { stream: true });
    let start = 0;
    for (let i = 0; i < buffer.length; i++) {
      const ch = buffer[i];
      if (ch !== '\n' && ch !== '\r') {
        continue;
      }
      if (ch === '\r' && i === buffer.length - 1) {
        break; // could be the first half of \r\n; wait for the next chunk
      }
      yield* line(buffer.slice(start, i));
      if (ch === '\r' && buffer[i + 1] === '\n') {
        i++;
      }
      start = i + 1;
    }
    buffer = buffer.slice(start);
  }
  // A last line ending in a lone \r is complete; text without any ending is not, and neither is an open event.
  if (buffer.endsWith('\r')) {
    yield* line(buffer.slice(0, -1));
  }
}
