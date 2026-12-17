import { Component, computed, effect, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { SourceRef } from '../../api/api-client';
import { AnswerView } from '../../components/answer-view/answer-view';
import { CitationPanel } from '../../components/citation-panel/citation-panel';
import { Composer } from '../../components/composer/composer';
import { Turnstile } from '../../components/turnstile/turnstile.component';
import { pauseMessage } from '../../components/wake-banner/wake-banner';
import { SearchModeToggle } from '../../components/search-mode-toggle/search-mode-toggle';
import { ApiStatusStore } from '../../state/api-status.store';
import { ChallengeStore } from '../../state/challenge.store';
import { ChatStore } from '../../state/chat.store';
import { SessionStore } from '../../state/session.store';

const NO_ANSWERS = 'Answers are unavailable on this server (no OpenRouter key). Search still works.';

/** Ask about one client. The store is this page's own, so another client starts from an empty chat. */
@Component({
  selector: 'app-chat-page',
  imports: [RouterLink, AnswerView, CitationPanel, Composer, SearchModeToggle, Turnstile],
  providers: [ChatStore],
  templateUrl: './chat.html',
  styleUrl: './chat.css',
})
export class ChatPage {
  private readonly session = inject(SessionStore);
  private readonly status = inject(ApiStatusStore);
  protected readonly chat = inject(ChatStore);
  protected readonly challenge = inject(ChallengeStore);

  readonly clientId = input.required<string>();
  protected readonly name = computed(() => this.session.clientName(this.clientId()) ?? this.clientId());
  /** Why the box is off: the server is starting, the demo is paused, or answers aren't configured. */
  protected readonly unavailable = computed(() => {
    const pause = this.status.pause();
    if (pause) {
      return pauseMessage(pause.reason, pause.until);
    }
    if (this.status.state() === 'waking' || this.status.state() === 'checking') {
      return 'Waiting for the demo server to wake up.';
    }
    if (this.status.state() === 'unreachable') {
      return 'The demo server is not responding.';
    }
    return this.session.health.hasValue() && !this.session.health.value().answers ? NO_ANSWERS : null;
  });

  /** Read by a screen reader when an answer ends; deltas are not announced. An error has its own role="alert". */
  protected readonly announcement = computed(() => {
    switch (this.chat.current()?.status) {
      case 'done':
      case 'refused':
        return 'The answer is ready.';
      case 'cancelled':
        return 'The answer was stopped.';
      default:
        return '';
    }
  });

  /** What had focus when the panel opened; Esc or Close puts focus back there. */
  private opener: HTMLElement | null = null;

  protected open(source: SourceRef): void {
    // Closing returns to the opener of the source being shown, so every open records it (focus can't be in the
    // panel here, but a click inside it must never become the opener).
    const active = document.activeElement;
    if (active instanceof HTMLElement && !active.closest('app-citation-panel')) {
      this.opener = active;
    }
    this.chat.openSource.set(source);
  }

  protected close(restoreFocus: boolean): void {
    this.chat.openSource.set(null);
    const opener = this.opener;
    this.opener = null;
    if (restoreFocus && opener?.isConnected) {
      opener.focus();
    }
  }

  constructor() {
    effect(() => {
      this.chat.setClient(this.clientId());
      this.opener = null;
    });
  }
}
