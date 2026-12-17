import { Injectable } from '@angular/core';

export const TURNSTILE_SCRIPT =
  'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit';

/** The part of Cloudflare's `window.turnstile` this app uses. */
export interface TurnstileGlobal {
  render(
    container: HTMLElement,
    options: {
      sitekey: string;
      callback: (token: string) => void;
      'expired-callback': () => void;
      'error-callback': () => void;
      'timeout-callback'?: () => void;
      theme?: 'auto' | 'light' | 'dark';
    },
  ): string;
  reset(widgetId: string): void;
  remove(widgetId: string): void;
}

declare global {
  interface Window {
    turnstile?: TurnstileGlobal;
  }
}

/** Loads Cloudflare's script once, and only when a widget is about to be drawn. Tests replace this class. */
@Injectable({ providedIn: 'root' })
export class TurnstileApi {
  private loading: Promise<TurnstileGlobal> | null = null;

  load(): Promise<TurnstileGlobal> {
    this.loading ??= new Promise<TurnstileGlobal>((resolve, reject) => {
      const script = document.createElement('script');
      script.src = TURNSTILE_SCRIPT;
      script.async = true;
      script.onload = () =>
        window.turnstile ? resolve(window.turnstile) : reject(new Error('Turnstile did not start'));
      script.onerror = () => {
        this.loading = null;
        reject(new Error('Turnstile could not be loaded'));
      };
      document.head.appendChild(script);
    });
    return this.loading;
  }
}
