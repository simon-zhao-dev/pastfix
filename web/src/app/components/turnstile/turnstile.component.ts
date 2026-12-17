import {
  Component,
  DestroyRef,
  effect,
  ElementRef,
  inject,
  signal,
  untracked,
  viewChild,
} from '@angular/core';
import { ChallengeStore } from '../../state/challenge.store';
import { TurnstileApi, type TurnstileGlobal } from './turnstile-api';

/**
 * The Cloudflare Turnstile widget (Managed mode: a checkbox only for visitors it is unsure of). It draws nothing, and
 * loads no script, unless the server asks for a check and a site key is configured. The token goes to the
 * `ChallengeStore`; a reset there (after each answer) asks Cloudflare for a fresh one.
 */
@Component({
  selector: 'app-turnstile',
  template: `
    @if (challenge.required()) {
      <div #host class="widget" aria-label="Bot check"></div>
      @if (failed()) {
        <p class="note" role="alert">
          The bot check could not be loaded. Reload the page to try again.
        </p>
      }
    }
  `,
  styles:
    '.widget { margin-top: 0.5rem; } .note { color: var(--muted); font-size: 0.9rem; margin: 0.5rem 0 0; }',
})
export class Turnstile {
  protected readonly challenge = inject(ChallengeStore);
  private readonly api = inject(TurnstileApi);
  private readonly host = viewChild<ElementRef<HTMLElement>>('host');
  private widget: { turnstile: TurnstileGlobal; id: string } | null = null;
  private seenResets = 0;
  protected readonly failed = signal(false);

  constructor() {
    effect(() => {
      const host = this.host()?.nativeElement;
      if (host && !this.widget) {
        untracked(() => void this.draw(host));
      }
    });
    effect(() => {
      const resets = this.challenge.resets();
      if (resets !== this.seenResets) {
        this.seenResets = resets;
        this.widget?.turnstile.reset(this.widget.id);
      }
    });
    inject(DestroyRef).onDestroy(() => {
      this.widget?.turnstile.remove(this.widget.id);
      this.widget = null;
    });
  }

  private async draw(host: HTMLElement): Promise<void> {
    const siteKey = this.challenge.siteKey;
    if (!siteKey) {
      return;
    }
    try {
      const turnstile = await this.api.load();
      if (!host.isConnected || this.widget) {
        return;
      }
      const id = turnstile.render(host, {
        sitekey: siteKey,
        theme: 'auto',
        callback: (token) => this.challenge.setToken(token),
        'expired-callback': () => this.challenge.setToken(null),
        'error-callback': () => this.challenge.setToken(null),
      });
      this.widget = { turnstile, id };
    } catch {
      this.failed.set(true);
    }
  }
}
