import { HttpErrorResponse } from '@angular/common/http';
import { Component, computed, inject, OnInit, signal } from '@angular/core';
import { runtimeConfig } from '../config/app-config';
import { AdminApi, type AdminUsage } from './admin-api';
import { AdminAuth } from './admin-auth';

type View = 'unavailable' | 'starting' | 'signed-out' | 'loading' | 'forbidden' | 'failed' | 'ready';

export interface Meter {
  label: string;
  text: string;
  percent: number;
  /** Where the guard's line is, in percent, or null when the meter has none. */
  guard: number | null;
}

const MB = 1024 * 1024;
const percentOf = (value: number, limit: number) => (limit > 0 ? Math.min(100, (value / limit) * 100) : 0);
const round = (n: number, digits = 1) => n.toFixed(digits);

/** The admin usage page: sign in with Entra, then today's meters, the last 30 days and the per-client table. */
@Component({
  selector: 'app-admin-page',
  templateUrl: './admin-page.html',
  styleUrl: './admin-page.css',
})
export class AdminPage implements OnInit {
  private readonly auth = inject(AdminAuth, { optional: true });
  private readonly api = inject(AdminApi, { optional: true });

  protected readonly view = signal<View>(runtimeConfig().admin && this.auth && this.api ? 'starting' : 'unavailable');
  protected readonly usage = signal<AdminUsage | null>(null);
  protected readonly account = computed(() => this.auth?.account() ?? null);
  protected readonly failure = signal('');

  protected readonly meters = computed<Meter[]>(() => {
    const today = this.usage()?.today;
    if (!today) return [];
    const guard = today.guardFraction * 100;
    return [
      {
        label: 'Model cost',
        text: `$${today.costUsd.toFixed(3)} of $${today.capUsd.toFixed(2)}, ${round(percentOf(today.costUsd, today.capUsd), 0)}%`,
        percent: percentOf(today.costUsd, today.capUsd),
        guard: null,
      },
      {
        label: 'CPU time (F1)',
        text: `${round(today.cpuMs / 60_000)} of ${round(today.cpuLimitMs / 60_000, 0)} min, ${round(percentOf(today.cpuMs, today.cpuLimitMs), 0)}%`,
        percent: percentOf(today.cpuMs, today.cpuLimitMs),
        guard,
      },
      {
        label: 'Data sent (F1)',
        text: `${round(today.bytesOut / MB)} of ${round(today.bytesLimit / MB, 0)} MB, ${round(percentOf(today.bytesOut, today.bytesLimit), 0)}%`,
        percent: percentOf(today.bytesOut, today.bytesLimit),
        guard,
      },
    ];
  });

  async ngOnInit(): Promise<void> {
    if (this.view() === 'unavailable' || !this.auth) return;
    try {
      await this.auth.init();
    } catch (error) {
      return this.fail(error);
    }
    if (!this.auth.account()) {
      this.view.set('signed-out');
      return;
    }
    this.load();
  }

  protected signIn(): void {
    void this.auth?.signIn();
  }

  protected signOut(): void {
    void this.auth?.signOut();
  }

  protected load(): void {
    this.view.set('loading');
    this.api?.usage(30).subscribe({
      next: (usage) => {
        this.usage.set(usage);
        this.view.set('ready');
      },
      error: (error: unknown) => {
        if (error instanceof HttpErrorResponse && error.status === 403) this.view.set('forbidden');
        else if (error instanceof HttpErrorResponse && error.status === 401) this.view.set('signed-out');
        else this.fail(error);
      },
    });
  }

  private fail(error: unknown): void {
    this.failure.set(error instanceof HttpErrorResponse ? `The API answered ${error.status}.` : 'Sign-in or the request failed.');
    this.view.set('failed');
  }

  protected money = (n: number | null) => (n === null ? '–' : `$${n.toFixed(4)}`);
  protected ms = (n: number | null) => (n === null ? '–' : `${Math.round(n)} ms`);
  protected quota = (value: number, limit: number) => `${round(percentOf(value, limit), 0)}%`;
}
