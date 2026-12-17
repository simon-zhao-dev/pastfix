import type { AnswerEvent } from '../api/api-client';
import { AnswerStreamError, readAnswer } from './answer-stream';

function sse(...events: object[]): string {
  return events.map((e) => `event: ${(e as { type: string }).type}\ndata: ${JSON.stringify(e)}\n\n`).join('');
}

function fetchReturning(response: Response): typeof fetch {
  return () => Promise.resolve(response);
}

function stream(text: string): Response {
  return new Response(text, { status: 200, headers: { 'Content-Type': 'text/event-stream' } });
}

function problem(status: number, detail: string): Response {
  return new Response(JSON.stringify({ title: 'x', status, detail }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });
}

async function read(fetchImpl: typeof fetch, signal = new AbortController().signal): Promise<AnswerEvent[]> {
  const out: AnswerEvent[] = [];
  for await (const event of readAnswer('dental-clinic', 'q', 'keyword', signal, fetchImpl)) {
    out.push(event);
  }
  return out;
}

const done = { type: 'done', refused: false, truncated: false, droppedCitations: 0, firstTokenMs: 1, totalMs: 2 }; // as M2 sent it

describe('readAnswer', () => {
  it('posts the question and mode to the client route and yields typed events', async () => {
    let seen: { url: string; init?: RequestInit } | undefined;
    const fetchImpl: typeof fetch = (url, init) => {
      seen = { url: String(url), init };
      return Promise.resolve(stream(sse({ type: 'delta', text: 'Hi' }, done)));
    };
    const events = await read(fetchImpl);
    expect(events.map((e) => e.type)).toEqual(['delta', 'done']);
    expect(seen?.url).toBe('/api/clients/dental-clinic/answers');
    expect(seen?.init?.method).toBe('POST');
    expect(JSON.parse(String(seen?.init?.body))).toEqual({ question: 'q', mode: 'keyword' });
  });

  it('turns 400 and 503 problem responses into errors carrying the detail', async () => {
    for (const status of [400, 503]) {
      const error = await read(fetchReturning(problem(status, `detail ${status}`))).catch((e) => e);
      expect(error).toBeInstanceOf(AnswerStreamError);
      expect(error.message).toBe(`detail ${status}`);
      expect(error.status).toBe(status);
    }
  });

  it('carries the problem type and Retry-After', async () => {
    const response = new Response(JSON.stringify({ type: 'urn:pastfix:problem:daily-cap', detail: 'd' }), {
      status: 503,
      headers: { 'Content-Type': 'application/problem+json', 'Retry-After': '120' },
    });
    const error = await read(fetchReturning(response)).catch((e) => e);
    expect(error).toMatchObject({ problemType: 'urn:pastfix:problem:daily-cap', retryAfter: 120, status: 503 });
  });

  it('yields an error event and then ends', async () => {
    const events = await read(fetchReturning(stream(sse({ type: 'error', code: 'timeout', message: 'Too slow.' }))));
    expect(events).toEqual([{ type: 'error', code: 'timeout', message: 'Too slow.' }]);
  });

  it('reports a stream that ends without done or error as a lost connection', async () => {
    const error = await read(fetchReturning(stream(sse({ type: 'delta', text: 'Hi' })))).catch((e) => e);
    expect(error).toBeInstanceOf(AnswerStreamError);
    expect(error.message).toContain('connection was lost');
  });

  it('reports data that is not an event object as unreadable', async () => {
    for (const data of ['null', '5', 'not json']) {
      const error = await read(fetchReturning(stream(`event: delta\ndata: ${data}\n\n`))).catch((e) => e);
      expect(error).toBeInstanceOf(AnswerStreamError);
      expect(error.message).toContain('could not be read');
    }
  });

  it('reads done with removedIds (M3) and without it (M2)', async () => {
    const m3 = { ...done, removedIds: 1 };
    expect(await read(fetchReturning(stream(sse(m3))))).toEqual([m3]);
    expect(await read(fetchReturning(stream(sse(done))))).toEqual([done]);
  });

  it('skips event types it does not know', async () => {
    const events = await read(fetchReturning(stream(sse({ type: 'future', x: 1 }, done))));
    expect(events.map((e) => e.type)).toEqual(['done']);
  });

  it('cancels the body when the consumer stops reading', async () => {
    const controller = new AbortController();
    let cancelled = false;
    const body = new ReadableStream<Uint8Array>({
      start(c) {
        c.enqueue(new TextEncoder().encode(sse({ type: 'delta', text: 'Hi' })));
      },
      cancel() {
        cancelled = true;
      },
    });
    const fetchImpl: typeof fetch = () => Promise.resolve(new Response(body, { status: 200 }));
    const iterator = readAnswer('dental-clinic', 'q', 'keyword', controller.signal, fetchImpl);
    expect((await iterator.next()).value).toEqual({ type: 'delta', text: 'Hi' });
    await iterator.return(undefined);
    expect(cancelled).toBe(true); // closing the iterator cancels the body, which closes the connection
  });

  it('sends the Turnstile token as a header, and no header without one', async () => {
    const seen: RequestInit[] = [];
    const fetchImpl: typeof fetch = (_input, init) => {
      seen.push(init!);
      return Promise.resolve(new Response('event: done\ndata: {"type":"done"}\n\n', { status: 200 }));
    };
    const signal = new AbortController().signal;
    for await (const _ of readAnswer('c', 'q', 'keyword', signal, fetchImpl, 'tok')) void _;
    for await (const _ of readAnswer('c', 'q', 'keyword', signal, fetchImpl)) void _;
    expect((seen[0].headers as Record<string, string>)['X-Turnstile-Token']).toBe('tok');
    expect(seen[1].headers).not.toHaveProperty('X-Turnstile-Token');
  });
});
