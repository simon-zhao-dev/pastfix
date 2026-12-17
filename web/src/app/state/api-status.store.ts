import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { computed, DestroyRef, inject, Injectable, signal } from '@angular/core';
import type { HealthResponse, ProblemDetails } from '../api/api-client';
import { apiUrl } from '../api/api-url';
import { runtimeConfig } from '../config/app-config';

export const WAKING_AFTER_MS = 1500;
export const UNREACHABLE_AFTER_MS = 90_000;
export const RETRY_MS = 3000;
const SLOW_RETRY_MS = 30_000;
const RECHECK_MS = 60_000;

/** `checking` until the first answer is slow, `waking` after 1.5 s, `unreachable` after 90 s, `failed` on a problem response. */
export type ApiState = 'checking' | 'ok' | 'waking' | 'unreachable' | 'failed';
export type KnownPauseReason = 'daily-cap' | 'daily-quota' | 'database-paused' | 'update-pending' | 'state-unwritable';
/** A reason health may send that this build doesn't know yet is still a pause (shown with a generic message). */
export type PauseReason = KnownPauseReason | (string & {});
export interface Pause {
  reason: PauseReason;
  until: Date | null;
}

const PROBLEM_PREFIX = 'urn:pastfix:problem:';
/** The problem types that are pauses; other problem types (a visitor limit, say) are not. */
const REASONS: readonly string[] = ['daily-cap', 'daily-quota', 'database-paused', 'update-pending', 'state-unwritable'];

/**
 * Whether the API is up, from `GET /api/health` at app start. A cold F1 app answers late or not at all, so a network
 * error, 502, 504 or a 503 that is not a problem response is a cold-start sign and health is retried every 3 s; a
 * problem response is a real answer from the API and is shown as it is. Health also says whether answers (or, for
 * `daily-quota`, everything) are paused; a problem seen on any other call can be reported with `notePause`.
 */
@Injectable({ providedIn: 'root' })
export class ApiStatusStore {
  private readonly http = inject(HttpClient);
  private readonly timers = new Set<ReturnType<typeof setTimeout>>();
  private done = false;

  readonly state = signal<ApiState>('checking');
  readonly health = signal<HealthResponse | null>(null);
  /** The problem's detail when the health call itself got a problem response. */
  readonly problem = signal<string | null>(null);
  private readonly reported = signal<Pause | null>(null);
  readonly coldStartSeconds = runtimeConfig().coldStartSeconds;

  /** Ticks when a pause's end time passes, so `pause` re-evaluates. */
  private readonly now = signal(Date.now());
  private pauseTimer: ReturnType<typeof setTimeout> | undefined;

  /** The pause in force: from health or a problem response, and gone once its end time has passed. */
  readonly pause = computed<Pause | null>(() => {
    const health = this.health();
    const reason = health?.pauseReason;
    const fromHealth: Pause | null = reason
      ? { reason, until: health.pausedUntil ? new Date(health.pausedUntil) : null }
      : null;
    const now = this.now();
    return [fromHealth, this.reported()].find((p) => p && (p.until === null || p.until.getTime() > now)) ?? null;
  });
  /** Keyword search, lookups and answers are all off: no request other than health is made. */
  readonly searchPaused = computed(() => this.pause()?.reason === 'daily-quota');
  /** The client list may be requested: the API answered, even if only with a problem. */
  readonly ready = computed(() => this.state() === 'ok' || this.state() === 'failed');

  constructor() {
    const startedAt = Date.now();
    this.after(WAKING_AFTER_MS, () => this.state() === 'checking' && this.state.set('waking'));
    this.after(UNREACHABLE_AFTER_MS, () => !this.done && this.state.set('unreachable'));
    this.check(startedAt);
    inject(DestroyRef).onDestroy(() => {
      this.timers.forEach(clearTimeout);
      clearTimeout(this.pauseTimer);
    });
  }

  /** Records a pause learned from a problem response (its `type` and `Retry-After` seconds), if it is one. */
  notePause(type: string | null | undefined, retryAfterSeconds: number | null): void {
    const reason = type?.startsWith(PROBLEM_PREFIX) ? type.slice(PROBLEM_PREFIX.length) : null;
    if (reason && REASONS.includes(reason)) {
      const until = retryAfterSeconds === null ? null : new Date(Date.now() + retryAfterSeconds * 1000);
      this.reported.set({ reason, until });
      this.watchPause();
    }
  }

  /** An answer got through, so a pause learned from an earlier problem is over. */
  clearPause(): void {
    this.reported.set(null);
  }

  /**
   * A pause with an end time is dropped when it passes; one without (an update, say) is re-checked against health
   * every minute, and a pause learned from a problem response goes once health no longer reports one.
   */
  private watchPause(): void {
    clearTimeout(this.pauseTimer);
    const pause = this.pause();
    if (!pause) {
      return;
    }
    this.now.set(Date.now());
    const wait = pause.until ? Math.min(Math.max(pause.until.getTime() - Date.now(), 0) + 50, 2 ** 31 - 1) : RECHECK_MS;
    this.pauseTimer = setTimeout(() => {
      this.now.set(Date.now());
      if (pause.until) {
        this.watchPause();
      } else {
        this.recheck();
      }
    }, wait);
  }

  private recheck(): void {
    this.http.get<HealthResponse>(apiUrl('/api/health')).subscribe({
      next: (health) => {
        this.health.set(health);
        if (this.reported()?.until === null) {
          this.reported.set(null);
        }
        this.watchPause();
      },
      error: () => this.watchPause(),
    });
  }

  private check(startedAt: number): void {
    this.http.get<HealthResponse>(apiUrl('/api/health')).subscribe({
      next: (health) => {
        this.done = true;
        this.health.set(health);
        this.state.set('ok');
        this.watchPause();
      },
      error: (error: unknown) => {
        const response = error instanceof HttpErrorResponse ? error : null;
        const problem = isProblem(response) ? (response?.error as ProblemDetails | null) : null;
        if (problem) {
          this.done = true;
          this.notePause(problem.type, retryAfter(response));
          this.problem.set(problem.detail ?? problem.title ?? null);
          this.state.set('failed');
        } else {
          const delay = Date.now() - startedAt >= UNREACHABLE_AFTER_MS ? SLOW_RETRY_MS : RETRY_MS;
          this.after(delay, () => this.check(startedAt));
        }
      },
    });
  }

  private after(ms: number, action: () => void): void {
    const id = setTimeout(() => {
      this.timers.delete(id);
      action();
    }, ms);
    this.timers.add(id);
  }
}

export function isProblem(response: { headers: { get(name: string): string | null } } | null): boolean {
  return !!response?.headers.get('content-type')?.includes('problem+json');
}

export function retryAfter(response: { headers: { get(name: string): string | null } } | null): number | null {
  const seconds = Number(response?.headers.get('retry-after'));
  return Number.isFinite(seconds) && seconds > 0 ? seconds : null;
}

/** Whole hours (at least 1) until `until`, or until the next 00:00 UTC when it isn't known, for "in N h". */
export function hoursUntil(until: Date | null, now = new Date()): number {
  const target = until ?? new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate() + 1));
  return Math.max(1, Math.ceil((target.getTime() - now.getTime()) / 3_600_000));
}
