import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { SessionStore } from '../../state/session.store';

/** Placeholder for the chat route; the streaming chat replaces it in the next task. */
@Component({
  selector: 'app-chat-page',
  imports: [RouterLink],
  template: `
    <p><a routerLink="/">All clients</a></p>
    <h1>{{ name() }}</h1>
  `,
})
export class ChatPage {
  private readonly session = inject(SessionStore);
  readonly clientId = input.required<string>();
  protected readonly name = computed(() => this.session.clientName(this.clientId()) ?? this.clientId());
}
