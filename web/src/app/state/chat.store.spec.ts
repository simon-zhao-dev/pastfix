import { provideHttpClient } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import type { SearchMode } from '../api/api-client';
import { ChatStore } from './chat.store';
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

function setup(mode: SearchMode = 'keyword') {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      ChatStore,
      { provide: SessionStore, useValue: { searchMode: () => mode } },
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
});
