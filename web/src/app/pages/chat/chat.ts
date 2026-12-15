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
    // When the panel is already open the opener stays the first one, so closing returns to where the user began.
    if (!this.chat.openSource() && document.activeElement instanceof HTMLElement) {
      this.opener = document.activeElement;
    }
    this.chat.openSource.set(source);
  }

  protected close(): void {
    this.chat.openSource.set(null);
    const opener = this.opener;
    this.opener = null;
    if (opener?.isConnected) {
      opener.focus();
    }
  }

  constructor() {
    effect(() => this.chat.setClient(this.clientId()));
  }
}
