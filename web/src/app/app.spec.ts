import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router, withComponentInputBinding } from '@angular/router';
import type { HealthResponse } from './api/api-client';
import { App } from './app';
import { routes } from './app.routes';
import { ChatStore } from './state/chat.store';

const health: HealthResponse = {
  status: 'ok',
  clients: 1,
  searchMode: 'keyword',
  searchModes: ['keyword'],
  embeddingModel: null,
  answers: true,
  pausedUntil: null,
  pauseReason: null,
  challenge: false,
};

async function openChat() {
  TestBed.configureTestingModule({
    providers: [provideRouter(routes, withComponentInputBinding()), provideHttpClient(), provideHttpClientTesting()],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(App);
  await TestBed.inject(Router).navigateByUrl('/clients/acme');
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  return {
    http,
    fixture,
    el,
    banner: () => el.querySelector('app-wake-banner')?.textContent?.replace(/\s+/g, ' ').trim() ?? '',
    box: () => el.querySelector<HTMLTextAreaElement>('textarea')!,
    async flushHealth(body: HealthResponse) {
      http.expectOne('/api/health').flush(body);
      fixture.detectChanges();
      await vi.advanceTimersByTimeAsync(0);
      fixture.detectChanges();
    },
  };
}

describe('App states', () => {
  beforeEach(() => {
    localStorage.clear();
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-17T21:00:00Z')); // before the pauses below end, whatever today is
  });
  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it('composer is disabled while waking and while paused', async () => {
    const page = await openChat();
    expect(page.box().disabled).toBe(true); // the health check has not answered
    await vi.advanceTimersByTimeAsync(1500);
    page.fixture.detectChanges();
    expect(page.banner()).toContain('Waking up the demo server. It sleeps after 20 minutes without visitors');
    expect(page.box().disabled).toBe(true);

    await page.flushHealth({ ...health, pausedUntil: '2026-12-18T00:00:00Z', pauseReason: 'daily-cap' });
    expect(page.banner()).not.toContain('Waking up');
    expect(page.box().disabled).toBe(true);
  });

  it('health pausedUntil shows the banner before any question', async () => {
    const page = await openChat();
    await page.flushHealth({ ...health, pausedUntil: '2026-12-18T00:00:00Z', pauseReason: 'daily-cap' });
    expect(page.banner()).toBe("Today's budget for AI answers is used; answers come back at 00:00 UTC. Keyword search still works.");
  });

  it('health daily-quota shows the resting banner before any question', async () => {
    const quota = await openChat();
    await quota.flushHealth({ ...health, pausedUntil: '2026-12-18T00:00:00Z', pauseReason: 'daily-quota' });
    expect(quota.banner()).toMatch(/^The demo is resting until 00:00 UTC \(in \d+ h\) because it used most of today's free Azure allowance\./);
  });

  it('daily-quota 503 shows the resting banner and disables search and composer', async () => {
    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockImplementation(() =>
      Promise.resolve(
        new Response(JSON.stringify({ type: 'urn:pastfix:problem:daily-quota', status: 503, detail: 'Resting.' }), {
          status: 503,
          headers: { 'Content-Type': 'application/problem+json', 'Retry-After': '7200' },
        }),
      ),
    );
    const page = await openChat();
    await page.flushHealth(health);
    expect(page.box().disabled).toBe(false);
    expect(page.banner()).toBe('');

    const chat = page.fixture.debugElement.query((d) => d.componentInstance instanceof Object && !!d.injector.get(ChatStore, null));
    await chat.injector.get(ChatStore).ask('How do I reset it?');
    page.fixture.detectChanges();

    expect(page.banner()).toContain('The demo is resting until 00:00 UTC');
    expect(page.box().disabled).toBe(true);
    expect(fetchSpy).toHaveBeenCalledTimes(1); // the answer only: no keyword search while resting
    expect(page.el.querySelector('.turn')?.textContent).toContain('Resting.');
    expect(page.el.querySelector('app-search-fallback')).toBeNull();
  });

  it('unreachable after 90 s explains the free-tier stop and the UTC reset', async () => {
    vi.setSystemTime(new Date('2026-12-17T20:59:00Z'));
    const page = await openChat();
    page.http.expectOne('/api/health').error(new ProgressEvent('error'));
    await vi.advanceTimersByTimeAsync(90_000);
    page.fixture.detectChanges();
    expect(page.banner()).toBe(
      "The demo server isn't responding. On Azure's free tier it is stopped for the rest of the day (until 00:00 UTC, in 3 h) when it uses its daily allowance, or it may be restarting. Try again later.",
    );
    expect(page.box().disabled).toBe(true);
  });
});
