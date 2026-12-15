import { Component, computed, effect, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { AnswerView } from '../../components/answer-view/answer-view';
import { Composer } from '../../components/composer/composer';
import { SearchModeToggle } from '../../components/search-mode-toggle/search-mode-toggle';
import { ChatStore } from '../../state/chat.store';
import { SessionStore } from '../../state/session.store';

const NO_ANSWERS = 'Answers are unavailable on this server (no OpenRouter key). Search still works.';

/** Ask about one client. The store is this page's own, so another client starts from an empty chat. */
@Component({
  selector: 'app-chat-page',
  imports: [RouterLink, AnswerView, Composer, SearchModeToggle],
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

  /** Read by a screen reader when an answer ends; deltas are not announced. */
  protected readonly announcement = computed(() => {
    switch (this.chat.current()?.status) {
      case 'done':
      case 'refused':
        return 'The answer is ready.';
      case 'error':
        return 'The answer failed.';
      case 'cancelled':
        return 'The answer was stopped.';
      default:
        return '';
    }
  });

  constructor() {
    effect(() => this.chat.setClient(this.clientId()));
  }
}
