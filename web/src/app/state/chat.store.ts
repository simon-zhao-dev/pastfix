import { DestroyRef, inject, Injectable, computed, signal } from '@angular/core';
import type { SearchMode, SourceRef, UsageEvent } from '../api/api-client';
import { AnswerStreamError, readAnswer } from '../answers/answer-stream';
import { ApiStatusStore } from './api-status.store';
import { ChallengeStore } from './challenge.store';
import { SessionStore } from './session.store';

/** Problems after which the turn offers keyword results for the same question (search itself still works). */
const SEARCH_INSTEAD = new Set(
  ['answer-limit', 'daily-cap', 'hybrid-limit', 'database-paused', 'update-pending', 'state-unwritable', 'challenge-unavailable'].map(
    (t) => `urn:pastfix:problem:${t}`,
  ),
);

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
  /** Show keyword results for this question under the error (the answer was limited, search still works). */
  searchInstead?: boolean;
}

/**
 * The chat page's state. Provided by the page itself, so leaving the page ends the store; `setClient` covers the
 * route being reused for another client: it aborts any in-flight answer and clears the turns.
 */
@Injectable()
export class ChatStore {
  private readonly session = inject(SessionStore);
  private readonly status = inject(ApiStatusStore);
  private readonly challenge = inject(ChallengeStore);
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
    if (!text || !clientId || this.isStreaming() || this.challenge.pending()) {
      return;
    }
    const controller = new AbortController();
    this.controller = controller;
    const mode = this.session.searchMode();
    // A token works once, so it is taken now and the widget is reset when the answer ends, however it ends.
    const token = this.challenge.token();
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
      },
    ]);
    this.openSource.set(null);

    try {
      for await (const event of readAnswer(clientId, text, mode, controller.signal, undefined, token)) {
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
            this.status.clearPause();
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
          if (error.problemType && SEARCH_INSTEAD.has(error.problemType) && !this.status.searchPaused()) {
            this.patch(id, { searchInstead: true });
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
      if (token) {
        this.challenge.reset();
      }
      if (this.controller === controller) {
        this.controller = null;
      }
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
