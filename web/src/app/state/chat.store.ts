import { DestroyRef, inject, Injectable, computed, signal } from '@angular/core';
import type { RunbookHit, SearchMode, SourceRef, TicketHit, UsageEvent } from '../api/api-client';
import { apiUrl } from '../api/api-url';
import { AnswerStreamError, readAnswer } from '../answers/answer-stream';
import { ApiStatusStore } from './api-status.store';
import { SessionStore } from './session.store';

/** Problems after which the turn offers keyword results for the same question (search itself still works). */
const SEARCH_INSTEAD = new Set(
  ['answer-limit', 'daily-cap', 'hybrid-limit', 'database-paused', 'update-pending'].map((t) => `urn:pastfix:problem:${t}`),
);
const FALLBACK_RESULTS = 3;

/** Keyword results shown under a turn whose answer was limited. */
export interface Fallback {
  status: 'loading' | 'done' | 'error';
  sources: SourceRef[];
}

export type TurnStatus = 'streaming' | 'done' | 'refused' | 'error' | 'cancelled';

/** One question and its answer. Earlier turns stay on screen but are never sent to the model. */
export interface Turn {
  id: number;
  question: string;
  mode: SearchMode;
  sources: SourceRef[];
  text: string;
  /** IDs from `citation` events; a chip is drawn only for these. */
  citations: ReadonlySet<string>;
  status: TurnStatus;
  usage: UsageEvent | null;
  dropped: number;
  truncated: boolean;
  /** What to show when status is `error`. */
  errorMessage: string | null;
  fallback?: Fallback | null;
}

/**
 * The chat page's state. Provided by the page itself, so leaving the page ends the store; `setClient` covers the
 * route being reused for another client: it aborts any in-flight answer and clears the turns.
 */
@Injectable()
export class ChatStore {
  private readonly session = inject(SessionStore);
  private readonly status = inject(ApiStatusStore);
  private controller: AbortController | null = null;
  private nextId = 1;

  /** The client this chat is about; the citation panel loads its sources for exactly this client. */
  readonly clientId = signal<string | null>(null);
  readonly turns = signal<Turn[]>([]);
  readonly openSource = signal<SourceRef | null>(null);
  readonly current = computed(() => this.turns().at(-1) ?? null);
  readonly isStreaming = computed(() => this.current()?.status === 'streaming');

  constructor() {
    inject(DestroyRef).onDestroy(() => this.controller?.abort());
  }

  setClient(clientId: string): void {
    if (clientId === this.clientId()) {
      return;
    }
    this.controller?.abort();
    this.controller = null;
    this.clientId.set(clientId);
    this.turns.set([]);
    this.openSource.set(null);
  }

  /** Asks one question with the search mode chosen right now. Resolves when the answer has ended. */
  async ask(question: string): Promise<void> {
    const text = question.trim();
    const clientId = this.clientId();
    if (!text || !clientId || this.isStreaming()) {
      return;
    }
    const controller = new AbortController();
    this.controller = controller;
    const mode = this.session.searchMode();
    const id = this.nextId++;
    this.turns.update((turns) => [
      ...turns,
      {
        id,
        question: text,
        mode,
        sources: [],
        text: '',
        citations: new Set(),
        status: 'streaming',
        usage: null,
        dropped: 0,
        truncated: false,
        errorMessage: null,
        fallback: null,
      },
    ]);
    this.openSource.set(null);

    try {
      for await (const event of readAnswer(clientId, text, mode, controller.signal)) {
        if (controller.signal.aborted) {
          return;
        }
        switch (event.type) {
          case 'sources':
            this.patch(id, { sources: event.sources });
            break;
          case 'delta':
            this.patch(id, (turn) => ({ text: turn.text + event.text }));
            break;
          case 'citation':
            this.patch(id, (turn) => ({ citations: new Set(turn.citations).add(event.id) }));
            break;
          case 'usage':
            this.patch(id, { usage: event });
            break;
          case 'done':
            this.patch(id, {
              status: event.refused ? 'refused' : 'done',
              dropped: event.droppedCitations,
              truncated: event.truncated,
            });
            break;
          case 'error':
            this.patch(id, { status: 'error', errorMessage: event.message });
            break;
        }
      }
    } catch (error) {
      if (!controller.signal.aborted) {
        if (error instanceof AnswerStreamError) {
          this.status.notePause(error.problemType, error.retryAfter ?? null);
          if (error.problemType && SEARCH_INSTEAD.has(error.problemType)) {
            void this.searchInstead(id, clientId, text);
          }
        }
        this.patch(id, {
          status: 'error',
          errorMessage:
            error instanceof AnswerStreamError
              ? error.message
              : "Couldn't reach the PastFix API. Check your connection and try again.",
        });
      }
    } finally {
      if (this.controller === controller) {
        this.controller = null;
      }
    }
  }

  /** Loads the top keyword results for a question whose answer was refused, so the turn still helps. */
  private async searchInstead(id: number, clientId: string, question: string): Promise<void> {
    this.patch(id, { fallback: { status: 'loading', sources: [] } });
    const query = `?q=${encodeURIComponent(question)}&max=${FALLBACK_RESULTS}&mode=keyword`;
    const get = async <T>(url: string): Promise<T[]> => {
      const response = await fetch(url + query);
      if (!response.ok) {
        throw new Error(String(response.status));
      }
      return (await response.json()) as T[];
    };
    try {
      const [runbooks, tickets] = await Promise.all([
        get<RunbookHit>(apiUrl('/api/clients/{clientId}/runbooks/search', { clientId })),
        get<TicketHit>(apiUrl('/api/clients/{clientId}/tickets/search', { clientId })),
      ]);
      const sources: SourceRef[] = [
        ...runbooks.map((r) => ({
          id: `${r.runbookId}#${r.section}`,
          kind: 'runbook' as const,
          title: r.title,
          section: r.section,
          runbookId: r.runbookId,
        })),
        ...tickets.map((t) => ({ id: t.ticketId, kind: 'ticket' as const, title: t.title, ticketId: t.ticketId })),
      ];
      if (this.clientId() === clientId) {
        this.patch(id, { fallback: { status: 'done', sources } });
      }
    } catch {
      this.patch(id, { fallback: { status: 'error', sources: [] } });
    }
  }

  /** Stops the answer in progress; the text received so far stays, marked cancelled. */
  stop(): void {
    const turn = this.current();
    if (!this.controller || !turn || turn.status !== 'streaming') {
      return;
    }
    this.controller.abort();
    this.patch(turn.id, { status: 'cancelled' });
  }

  private patch(id: number, change: Partial<Turn> | ((turn: Turn) => Partial<Turn>)): void {
    this.turns.update((turns) =>
      turns.map((turn) => (turn.id === id ? { ...turn, ...(typeof change === 'function' ? change(turn) : change) } : turn)),
    );
  }
}
