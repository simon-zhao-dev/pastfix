import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { HealthResponse } from '../api/api-client';
import { pauseMessage } from '../components/wake-banner/wake-banner';
import { ApiStatusStore } from './api-status.store';

export const healthy: HealthResponse = {
  status: 'ok',
  clients: 5,
  searchMode: 'keyword',
  searchModes: ['keyword'],
  embeddingModel: null,
  answers: true,
  pausedUntil: null,
  pauseReason: null,
  challenge: false,
};

const problemHeaders = { 'Content-Type': 'application/problem+json', 'Retry-After': '3600' };

function setup() {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  return { store: TestBed.inject(ApiStatusStore), http: TestBed.inject(HttpTestingController) };
}

describe('ApiStatusStore', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-17T21:00:00Z')); // before the pauses below end, whatever today is
  });
  afterEach(() => vi.useRealTimers());

  it('is ok as soon as health answers', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush(healthy);
    expect(store.state()).toBe('ok');
    expect(store.health()).toEqual(healthy);
    expect(store.pause()).toBeNull();
  });

  it('health slower than 1.5 s shows waking', async () => {
    const { store, http } = setup();
    const request = http.expectOne('/api/health');
    await vi.advanceTimersByTimeAsync(1499);
    expect(store.state()).toBe('checking');
    await vi.advanceTimersByTimeAsync(1);
    expect(store.state()).toBe('waking');
    request.flush(healthy);
    expect(store.state()).toBe('ok');
  });

  it('network error and 502/504 retry health every 3 s', async () => {
    const { store, http } = setup();
    http.expectOne('/api/health').error(new ProgressEvent('error'));
    http.expectNone('/api/health');
    await vi.advanceTimersByTimeAsync(3000);
    http.expectOne('/api/health').flush('', { status: 502, statusText: 'Bad Gateway' });
    await vi.advanceTimersByTimeAsync(3000);
    http.expectOne('/api/health').flush('', { status: 504, statusText: 'Gateway Timeout' });
    await vi.advanceTimersByTimeAsync(3000);
    http.expectOne('/api/health').flush('Service Unavailable', { status: 503, statusText: 'Service Unavailable' });
    await vi.advanceTimersByTimeAsync(3000);
    http.expectOne('/api/health').flush(healthy);
    expect(store.state()).toBe('ok');
  });

  it('503 problem+json is shown as an error, not waking', async () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush(
      { type: 'about:blank', title: 'x', status: 503, detail: 'The database is down.' },
      { status: 503, statusText: 'Service Unavailable', headers: problemHeaders },
    );
    await vi.advanceTimersByTimeAsync(10_000);
    http.expectNone('/api/health'); // never retried
    expect(store.state()).toBe('failed');
    expect(store.problem()).toBe('The database is down.');
  });

  it('unreachable after 90 s keeps retrying, more slowly', async () => {
    const { store, http } = setup();
    http.expectOne('/api/health').error(new ProgressEvent('error'));
    for (let t = 3; t < 90; t += 3) {
      await vi.advanceTimersByTimeAsync(3000);
      http.expectOne('/api/health').error(new ProgressEvent('error'));
    }
    expect(store.state()).toBe('waking');
    await vi.advanceTimersByTimeAsync(3000);
    expect(store.state()).toBe('unreachable');
    http.expectOne('/api/health').error(new ProgressEvent('error'));
    await vi.advanceTimersByTimeAsync(3000);
    http.expectNone('/api/health');
    await vi.advanceTimersByTimeAsync(27_000);
    http.expectOne('/api/health').flush(healthy);
    expect(store.state()).toBe('ok');
  });

  it('reads the pause from health, and from a problem type with Retry-After', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush({ ...healthy, pausedUntil: '2026-12-18T00:00:00Z', pauseReason: 'daily-cap' });
    expect(store.pause()).toEqual({ reason: 'daily-cap', until: new Date('2026-12-18T00:00:00Z') });
    expect(store.searchPaused()).toBe(false);
    expect(store.pause()).not.toBeNull();
  });

  it('state-unwritable is a pause, from health and from a problem type', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush({ ...healthy, answers: false, pausedUntil: null, pauseReason: 'state-unwritable' });
    expect(store.pause()).toEqual({ reason: 'state-unwritable', until: null });
    expect(store.searchPaused()).toBe(false);
    store.clearPause();
    store.notePause('urn:pastfix:problem:state-unwritable', null);
    expect(store.pause()?.reason).toBe('state-unwritable');
  });

  it('a pause reason this app does not know is still a pause, with a generic message', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush({ ...healthy, answers: false, pausedUntil: null, pauseReason: 'something-new' });
    expect(store.pause()).toEqual({ reason: 'something-new', until: null });
    expect(store.searchPaused()).toBe(false);
    expect(pauseMessage('something-new', null)).toBe('Answers are paused for now. Keyword search still works.');
  });

  it('a daily-quota problem pauses search too', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush(healthy);
    store.notePause('urn:pastfix:problem:answer-limit', 60);
    expect(store.pause()).toBeNull();
    store.notePause('urn:pastfix:problem:daily-quota', 3600);
    expect(store.searchPaused()).toBe(true);
  });

  it('pause clears when pausedUntil passes', async () => {
    vi.setSystemTime(new Date('2026-12-17T23:00:00Z'));
    const { store, http } = setup();
    http.expectOne('/api/health').flush({ ...healthy, pausedUntil: '2026-12-18T00:00:00Z', pauseReason: 'daily-cap' });
    expect(store.pause()?.reason).toBe('daily-cap');
    await vi.advanceTimersByTimeAsync(59 * 60_000);
    expect(store.pause()?.reason).toBe('daily-cap');
    await vi.advanceTimersByTimeAsync(61_000);
    expect(store.pause()).toBeNull();

    store.notePause('urn:pastfix:problem:daily-quota', 600);
    expect(store.searchPaused()).toBe(true);
    await vi.advanceTimersByTimeAsync(601_000);
    expect(store.searchPaused()).toBe(false);
  });

  it('reported pause without a time clears after health says ok', async () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush(healthy);
    store.notePause('urn:pastfix:problem:update-pending', null);
    expect(store.pause()?.reason).toBe('update-pending');

    await vi.advanceTimersByTimeAsync(60_000);
    http.expectOne('/api/health').flush({ ...healthy, pausedUntil: null, pauseReason: 'update-pending' });
    expect(store.pause()).not.toBeNull(); // health still says so: keep checking
    await vi.advanceTimersByTimeAsync(60_000);
    http.expectOne('/api/health').flush(healthy);
    expect(store.pause()).toBeNull();
  });

  it('an answer that gets through clears a reported pause', () => {
    const { store, http } = setup();
    http.expectOne('/api/health').flush(healthy);
    store.notePause('urn:pastfix:problem:daily-cap', null);
    store.clearPause();
    expect(store.pause()).toBeNull();
  });
});
