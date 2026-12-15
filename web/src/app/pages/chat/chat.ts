import { Component, computed, effect, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { SourceRef } from '../../api/api-client';
import { AnswerView } from '../../components/answer-view/answer-view';
import { CitationPanel } from '../../components/citation-panel/citation-panel';
import { Composer } from '../../components/composer/composer';
import { SearchModeToggle } from '../../components/search-mode-toggle/search-mode-toggle';
import { ChatStore } from '../../state/chat.store';
import { SessionStore } from '../../state/session.store';

const NO_ANSWERS = 'Answers are unavailable on this server (no OpenRouter key). Search still works.';

/** Ask about one client. The store is this page's own, so another client starts from an empty chat. */
@Component({
  selector: 'app-chat-page',
  imports: [RouterLink, AnswerView, CitationPanel, Composer, SearchModeToggle],
  providers: [ChatStore],
  templateUrl: './chat.html',
  styleUrl: './chat.css',
})
export class ChatPage {
  private readonly session = inject(SessionStore);
  protected readonly chat = inject(ChatStore);

  readonly clientId = input.required<string>();
  protected readonly name = computed(() => this.session.clientName(this.clientId()) ?? this.clientId());
  protected readonly unavailable = computed(() =>
    this.session.health.hasValue() && !this.session.health.value().answers ? NO_ANSWERS : null,
  );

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
