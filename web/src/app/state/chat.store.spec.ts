import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import type { SearchMode } from '../api/api-client';
import { ChatStore } from './chat.store';
import { ApiStatusStore } from './api-status.store';
import { SessionStore } from './session.store';

const doneEvent = { type: 'done', refused: false, truncated: false, droppedCitations: 1, firstTokenMs: 1, totalMs: 2 };
const sourcesEvent = {
  type: 'sources',
  answerId: 'a',
  mode: 'keyword',
  sources: [{ id: 'DC-1', kind: 'ticket', title: 'T', ticketId: 'DC-1' }],
};

function sse(...events: object[]): string {
  return events.map((e) => `event: ${(e as { type: string }).type}\ndata: ${JSON.stringify(e)}\n\n`).join('');
}

const notePause = vi.fn();

function setup(mode: SearchMode = 'keyword') {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      ChatStore,
      { provide: SessionStore, useValue: { searchMode: () => mode } },
      { provide: ApiStatusStore, useValue: { notePause } },
    ],
  });
  const store = TestBed.inject(ChatStore);
  store.setClient('dental-clinic');
  return store;
}

describe('ChatStore', () => {
  let fetchSpy: ReturnType<typeof vi.spyOn>;

  beforeEach(() => {
    fetchSpy = vi.spyOn(globalThis, 'fetch');
  });
  afterEach(() => vi.restoreAllMocks());

  it('patches the last turn from each event and sends the mode chosen at send time', async () => {
    fetchSpy.mockResolvedValue(
      new Response(
        sse(
          sourcesEvent,
          { type: 'delta', text: 'Reset ' },
          { type: 'delta', text: 'it [DC-1]' },
          { type: 'citation', id: 'DC-1' },
          { type: 'usage', model: 'm', inputTokens: 1, outputTokens: 2, costUsd: 0.1, costSource: 'estimate' },
          doneEvent,
        ),
      ),
    );
    const store = setup('hybrid');
    await store.ask('  How? ');

    const turn = store.current()!;
    expect(turn).toMatchObject({ question: 'How?', mode: 'hybrid', text: 'Reset it [DC-1]', status: 'done', dropped: 1 });
    expect([...turn.citations]).toEqual(['DC-1']);
    expect(turn.sources).toHaveLength(1);
    expect(turn.usage?.model).toBe('m');
    expect(JSON.parse(String(fetchSpy.mock.calls[0][1]?.body))).toEqual({ question: 'How?', mode: 'hybrid' });
  });

  it('marks a refusal and keeps earlier turns', async () => {
    fetchSpy.mockImplementation(() =>
      Promise.resolve(new Response(sse(sourcesEvent, { type: 'delta', text: ' No.' }, { ...doneEvent, refused: true }))),
    );
    const store = setup();
    await store.ask('one');
    await store.ask('two');
    expect(store.turns().map((t) => t.status)).toEqual(['refused', 'refused']);
  });

  it('shows an error event and a problem response as an error turn', async () => {
    fetchSpy.mockResolvedValueOnce(new Response(sse({ type: 'error', code: 'timeout', message: 'Too slow.' })));
    const store = setup();
    await store.ask('q');
    expect(store.current()).toMatchObject({ status: 'error', errorMessage: 'Too slow.' });

    fetchSpy.mockResolvedValueOnce(new Response(JSON.stringify({ detail: 'No key.' }), { status: 503 }));
    await store.ask('q2');
    expect(store.current()).toMatchObject({ status: 'error', errorMessage: 'No key.' });
  });

  it('shows a friendly message when the network fails before any response', async () => {
    fetchSpy.mockRejectedValue(new TypeError('Failed to fetch'));
    const store = setup();
    await store.ask('q');
    expect(store.current()).toMatchObject({
      status: 'error',
      errorMessage: "Couldn't reach the PastFix API. Check your connection and try again.",
    });
  });

  function hangingResponse(signalOut: { signal?: AbortSignal | null }) {
    fetchSpy.mockImplementation((_url: unknown, init?: RequestInit) => {
      signalOut.signal = init?.signal;
      const body = new ReadableStream<Uint8Array>({
        start(c) {
          c.enqueue(new TextEncoder().encode(sse(sourcesEvent, { type: 'delta', text: 'Part' })));
          init?.signal?.addEventListener('abort', () => c.error(new DOMException('aborted', 'AbortError')));
        },
      });
      return Promise.resolve(new Response(body));
    });
  }

  async function untilText(store: ChatStore, text: string) {
    for (let i = 0; i < 50 && store.current()?.text !== text; i++) {
      await new Promise((r) => setTimeout(r));
    }
  }

  it('stop() aborts the request and marks the turn cancelled, keeping the text', async () => {
    const seen: { signal?: AbortSignal | null } = {};
    hangingResponse(seen);
    const store = setup();
    const asked = store.ask('q');
    await untilText(store, 'Part');
    expect(store.isStreaming()).toBe(true);

    store.stop();
    await asked;
    expect(seen.signal?.aborted).toBe(true);
    expect(store.current()).toMatchObject({ status: 'cancelled', text: 'Part' });
    expect(store.isStreaming()).toBe(false);
  });

  it('changing client aborts the answer and clears the turns', async () => {
    const seen: { signal?: AbortSignal | null } = {};
    hangingResponse(seen);
    const store = setup();
    const asked = store.ask('q');
    await untilText(store, 'Part');

    store.setClient('law-office');
    await asked;
    expect(seen.signal?.aborted).toBe(true);
    expect(store.turns()).toEqual([]);
  });

  it('ignores a question while one is streaming and an empty question', async () => {
    const seen: { signal?: AbortSignal | null } = {};
    hangingResponse(seen);
    const store = setup();
    const asked = store.ask('q');
    await untilText(store, 'Part');
    await store.ask('second');
    await store.ask('   ');
    expect(store.turns()).toHaveLength(1);
    store.stop();
    await asked;
  });

  describe('limited answers', () => {
    const runbookHit = { runbookId: 'outlook', title: 'Outlook sync', section: 'Quick checks', excerpt: 'x', path: 'p', score: 1 };
    const ticketHit = { ticketId: 'DC-1042', title: 'Mailbox stuck', opened: 'd', category: 'c', description: 'd', resolution: 'r', score: 1 };

    function limited(type: string, status: number, detail: string, retryAfter?: string) {
      const calls: string[] = [];
      fetchSpy.mockImplementation((url: unknown) => {
        const href = String(url);
        calls.push(href);
        if (href.includes('/answers')) {
          return Promise.resolve(
            new Response(JSON.stringify({ type, status, detail }), {
              status,
              headers: { 'Content-Type': 'application/problem+json', ...(retryAfter ? { 'Retry-After': retryAfter } : {}) },
            }),
          );
        }
        return Promise.resolve(Response.json(href.includes('/runbooks/') ? [runbookHit] : [ticketHit]));
      });
      return calls;
    }

    async function settle(store: ChatStore) {
      for (let i = 0; i < 50 && store.current()?.fallback?.status !== 'done'; i++) {
        await new Promise((r) => setTimeout(r));
      }
    }

    beforeEach(() => notePause.mockClear());

    it('answer 429 shows the detail and keyword results', async () => {
      const detail = '10 answers an hour per visitor. You can ask again in about 23 minutes.';
      const calls = limited('urn:pastfix:problem:answer-limit', 429, detail, '1380');
      const store = setup();
      await store.ask('How do I fix Outlook sync?');
      await settle(store);

      expect(store.current()).toMatchObject({ status: 'error', errorMessage: detail });
      expect(store.current()?.fallback?.status).toBe('done');
      expect(store.current()?.fallback?.sources.map((s) => s.id)).toEqual(['outlook#Quick checks', 'DC-1042']);
      expect(calls.filter((c) => c.includes('/search'))).toEqual([
        '/api/clients/dental-clinic/runbooks/search?q=How%20do%20I%20fix%20Outlook%20sync%3F&max=3&mode=keyword',
        '/api/clients/dental-clinic/tickets/search?q=How%20do%20I%20fix%20Outlook%20sync%3F&max=3&mode=keyword',
      ]);
      expect(notePause).toHaveBeenCalledWith('urn:pastfix:problem:answer-limit', 1380);
    });

    it('daily-cap 503 shows the detail and keyword results', async () => {
      limited('urn:pastfix:problem:daily-cap', 503, "The demo has used today's budget.", '3600');
      const store = setup();
      await store.ask('q');
      await settle(store);
      expect(store.current()).toMatchObject({ status: 'error', errorMessage: "The demo has used today's budget." });
      expect(store.current()?.fallback?.sources).toHaveLength(2);
      expect(notePause).toHaveBeenCalledWith('urn:pastfix:problem:daily-cap', 3600);
    });

    it('busy and daily-quota show the detail without keyword results', async () => {
      for (const type of ['busy', 'daily-quota']) {
        const calls = limited(`urn:pastfix:problem:${type}`, type === 'busy' ? 429 : 503, `detail ${type}`, '5');
        const store = setup();
        await store.ask('q');
        expect(store.current()).toMatchObject({ status: 'error', errorMessage: `detail ${type}` });
        expect(store.current()?.fallback).toBeFalsy();
        expect(calls).toHaveLength(1);
        TestBed.resetTestingModule();
      }
    });

    it('an OpenRouter-outage 503 (no type) stays a plain error', async () => {
      const calls = limited(null as unknown as string, 503, 'The embedding service is unavailable.');
      const store = setup();
      await store.ask('q');
      expect(store.current()).toMatchObject({ status: 'error', errorMessage: 'The embedding service is unavailable.' });
      expect(calls).toHaveLength(1);
    });

    it('answers are never retried', async () => {
      vi.useFakeTimers();
      try {
        const calls = limited('urn:pastfix:problem:answer-limit', 429, 'limit');
        const store = setup();
        await store.ask('q');
        await vi.advanceTimersByTimeAsync(120_000);
        expect(calls.filter((c) => c.includes('/answers'))).toHaveLength(1);
      } finally {
        vi.useRealTimers();
      }
    });
  });
});
