import { computed, inject, Injectable, signal } from '@angular/core';
import { runtimeConfig } from '../config/app-config';
import { ApiStatusStore } from './api-status.store';

/**
 * The Turnstile check (plan 6.8): whether the server wants one, and the token the widget has produced. Tokens work
 * once, so `reset` drops the token and asks the widget for a fresh one; the chat store calls it after each answer.
 */
@Injectable({ providedIn: 'root' })
export class ChallengeStore {
  private readonly status = inject(ApiStatusStore);

  /** The widget's site key from `config.json`; null means no widget (and the script is never loaded). */
  readonly siteKey = runtimeConfig().turnstileSiteKey;
  /** The server asks for a token (`/api/health` says `challenge: true`) and there is a site key to get one with. */
  readonly required = computed(() => this.siteKey !== null && this.status.health()?.challenge === true);
  readonly token = signal<string | null>(null);
  /** Goes up on every reset; the widget watches it. */
  readonly resets = signal(0);
  /** A token is needed and the widget hasn't produced one yet. */
  readonly pending = computed(() => this.required() && this.token() === null);

  /** Called by the widget when it has a token (or null when it expired or failed). */
  setToken(token: string | null): void {
    this.token.set(token);
  }

  reset(): void {
    this.token.set(null);
    this.resets.update((n) => n + 1);
  }
}
