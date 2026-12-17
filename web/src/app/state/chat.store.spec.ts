import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import type { SearchMode } from '../api/api-client';
import { ChatStore } from './chat.store';
import { ApiStatusStore } from './api-status.store';
import { SessionStore } from './session.store';
import { ChallengeStore } from './challenge.store';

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
const clearPause = vi.fn();

function setup(mode: SearchMode = 'keyword', challenge?: object) {
  TestBed.configureTestingModule({
    providers: [
      ...(challenge ? [{ provide: ChallengeStore, useValue: challenge }] : []),
      provideHttpClient(),
      ChatStore,
      { provide: SessionStore, useValue: { searchMode: () => mode } },
      { provide: ApiStatusStore, useValue: { notePause, clearPause, searchPaused: () => false } },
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
        return Promise.reject(new Error('nothing else is fetched here'));
      });
      return calls;
    }

    beforeEach(() => notePause.mockClear());

    it('answer 429 shows the detail and asks for keyword results', async () => {
      const detail = '10 answers an hour per visitor. You can ask again in about 23 minutes.';
      const calls = limited('urn:pastfix:problem:answer-limit', 429, detail, '1380');
      const store = setup();
      await store.ask('How do I fix Outlook sync?');

      expect(store.current()).toMatchObject({ status: 'error', errorMessage: detail, searchInstead: true });
      expect(calls).toHaveLength(1); // the results are loaded by SearchFallback, not here
      expect(notePause).toHaveBeenCalledWith('urn:pastfix:problem:answer-limit', 1380);
    });

    it('daily-cap 503 shows the detail and asks for keyword results', async () => {
      limited('urn:pastfix:problem:daily-cap', 503, "The demo has used today's budget.", '3600');
      const store = setup();
      await store.ask('q');
      expect(store.current()).toMatchObject({
        status: 'error',
        errorMessage: "The demo has used today's budget.",
        searchInstead: true,
      });
      expect(notePause).toHaveBeenCalledWith('urn:pastfix:problem:daily-cap', 3600);
    });

    it('state-unwritable 503 shows the detail and asks for keyword results', async () => {
      limited('urn:pastfix:problem:state-unwritable', 503, "Answers are paused because the demo can't record their usage right now.");
      const store = setup();
      await store.ask('q');
      expect(store.current()).toMatchObject({ status: 'error', searchInstead: true });
      expect(notePause).toHaveBeenCalledWith('urn:pastfix:problem:state-unwritable', null);
    });

    it('busy and daily-quota show the detail without keyword results', async () => {
      for (const type of ['busy', 'daily-quota']) {
        const calls = limited(`urn:pastfix:problem:${type}`, type === 'busy' ? 429 : 503, `detail ${type}`, '5');
        const store = setup();
        await store.ask('q');
        expect(store.current()).toMatchObject({ status: 'error', errorMessage: `detail ${type}` });
        expect(store.current()?.searchInstead).toBeFalsy();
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

  describe('Turnstile', () => {
    const challengeFake = (token: string | null) => ({
      token: () => token,
      pending: () => false,
      reset: vi.fn(),
    });

    it('sends the token as the X-Turnstile-Token header', async () => {
      fetchSpy.mockResolvedValue(new Response(sse(sourcesEvent, doneEvent)));
      const challenge = challengeFake('tok-1');
      const store = setup('keyword', challenge);
      await store.ask('How?');
      const headers = fetchSpy.mock.calls[0][1]?.headers as Record<string, string>;
      expect(headers['X-Turnstile-Token']).toBe('tok-1');
    });

    it('sends no header when no check is needed', async () => {
      fetchSpy.mockResolvedValue(new Response(sse(sourcesEvent, doneEvent)));
      const store = setup('keyword', challengeFake(null));
      await store.ask('How?');
      const headers = fetchSpy.mock.calls[0][1]?.headers as Record<string, string>;
      expect(headers).not.toHaveProperty('X-Turnstile-Token');
    });

    it('resets the widget after done and after an error', async () => {
      const challenge = challengeFake('tok');
      const store = setup('keyword', challenge);
      fetchSpy.mockResolvedValueOnce(new Response(sse(sourcesEvent, doneEvent)));
      await store.ask('one');
      expect(challenge.reset).toHaveBeenCalledTimes(1);

      fetchSpy.mockResolvedValueOnce(new Response(sse({ type: 'error', code: 'timeout', message: 'Too slow.' })));
      await store.ask('two');
      expect(challenge.reset).toHaveBeenCalledTimes(2);

      fetchSpy.mockRejectedValueOnce(new TypeError('Failed to fetch'));
      await store.ask('three');
      expect(challenge.reset).toHaveBeenCalledTimes(3);
    });

    it('shows the 403 challenge message and resets', async () => {
      const challenge = challengeFake('tok');
      fetchSpy.mockResolvedValue(
        new Response(
          JSON.stringify({ type: 'urn:pastfix:problem:challenge', detail: 'Please complete the check and ask again' }),
          { status: 403, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      );
      const store = setup('keyword', challenge);
      await store.ask('q');
      expect(store.current()).toMatchObject({ status: 'error', errorMessage: 'Please complete the check and ask again' });
      expect(challenge.reset).toHaveBeenCalled();
    });

    it('offers keyword results when the bot check cannot be reached', async () => {
      fetchSpy.mockResolvedValue(
        new Response(JSON.stringify({ type: 'urn:pastfix:problem:challenge-unavailable', detail: 'No bot check.' }), {
          status: 503,
          headers: { 'Content-Type': 'application/problem+json' },
        }),
      );
      const store = setup('keyword', challengeFake('tok'));
      await store.ask('q');
      expect(store.current()).toMatchObject({ status: 'error', errorMessage: 'No bot check.', searchInstead: true });
    });

    it('does not ask while the check has no token yet', async () => {
      const store = setup('keyword', { ...challengeFake(null), pending: () => true });
      await store.ask('q');
      expect(fetchSpy).not.toHaveBeenCalled();
      expect(store.turns()).toEqual([]);
    });
  });
});
