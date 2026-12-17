import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, Router, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import type { ClientInfo, HealthResponse } from '../../api/api-client';
import { routes } from '../../app.routes';

const clients: ClientInfo[] = [
  { id: 'acme', name: 'Acme Dental', description: 'Three-site dental group' },
  { id: 'birch', name: 'Birch Law', description: null },
];
const health: HealthResponse = {
  status: 'ok',
  clients: 2,
  searchMode: 'keyword',
  searchModes: ['keyword'],
  embeddingModel: null,
  answers: false,
  pausedUntil: null,
  pauseReason: null,
  challenge: false,
};

async function openPicker() {
  TestBed.configureTestingModule({
    providers: [provideRouter(routes, withComponentInputBinding()), provideHttpClient(), provideHttpClientTesting()],
  });
  const http = TestBed.inject(HttpTestingController);
  const harness = await RouterTestingHarness.create('/');
  http.expectOne('/api/health').flush(health);
  harness.detectChanges();
  http.expectOne('/api/clients').flush(clients);
  await harness.fixture.whenStable();
  harness.detectChanges();
  return harness;
}

describe('ClientPicker', () => {
  beforeEach(() => localStorage.clear());

  it('lists the clients from /api/clients as links', async () => {
    const harness = await openPicker();
    const links = Array.from(harness.routeNativeElement!.querySelectorAll<HTMLAnchorElement>('ul a'));
    expect(links.map((a) => a.querySelector('strong')?.textContent)).toEqual(['Acme Dental', 'Birch Law']);
    expect(links[0].textContent).toContain('Three-site dental group');
    expect(links[0].getAttribute('href')).toBe('/clients/acme');
  });

  it('opens the client page when a link is activated', async () => {
    // Enter on a focused link is the browser's own click activation; jsdom has no such default action, so the
    // test sends the click (the Playwright flow in a later task presses the key for real).
    const harness = await openPicker();
    harness.routeNativeElement!.querySelectorAll<HTMLAnchorElement>('ul a')[1].click();
    await harness.fixture.whenStable();
    expect(TestBed.inject(Router).url).toBe('/clients/birch');
    expect(harness.routeNativeElement!.querySelector('h1')?.textContent).toBe('Birch Law');
  });

  it('disables hybrid when the server only offers keyword', async () => {
    const harness = await openPicker();
    const radios = harness.routeNativeElement!.querySelectorAll<HTMLInputElement>('input[type=radio]');
    expect(Array.from(radios).map((r) => [r.value, r.disabled])).toEqual([
      ['keyword', false],
      ['hybrid', true],
    ]);
    expect(radios[0].checked).toBe(true);
  });
});
