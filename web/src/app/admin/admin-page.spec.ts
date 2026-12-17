import { HttpClient, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { loadRuntimeConfig } from '../config/app-config';
import { AdminApi, type AdminUsage } from './admin-api';
import { AdminAuth } from './admin-auth';
import { AdminPage } from './admin-page';
import { adminTokenInterceptor } from './admin-token.interceptor';

/** No MSAL, no network: a signed-in or signed-out account and a fixed token. */
class FakeAuth extends AdminAuth {
  readonly account = signal<string | null>(null);
  signIns = 0;
  signedOut = false;
  constructor(private readonly who: string | null) {
    super();
  }
  async init() {
    this.account.set(this.who);
  }
  async signIn() {
    this.signIns++;
  }
  async signOut() {
    this.signedOut = true;
  }
  async token() {
    return this.who ? 'tok-123' : null;
  }
}

const ADMIN = { tenantId: 't', clientId: 'c', apiScope: 'api://a/Admin.Read' };
const configure = (admin: unknown) =>
  loadRuntimeConfig(() => Promise.resolve(new Response(JSON.stringify({ apiBaseUrl: '', admin }))));

const usage: AdminUsage = {
  today: {
    day: '2026-12-17', costUsd: 0.031, capUsd: 0.25, cpuMs: 1_800_000, cpuLimitMs: 3_600_000,
    bytesOut: 82_575_360, bytesLimit: 165 * 1024 * 1024, guardFraction: 0.8, answers: 5, answered: 3, refused: 1,
    failed: 1, cancelled: 0, abandoned: 0, running: 0, pendingRows: 2, rejections: [{ reason: 'rate-limit', count: 4 }],
    neonWakes: 2, databaseBytes: 20 * 1024 * 1024, idsRemoved: 1,
  },
  days: [
    {
      day: '2026-12-16', answers: 10, answered: 8, refused: 1, failed: 1, cancelled: 0, abandoned: 0, costUsd: 0.08,
      costPerAnswer: 0.01, firstTokenP50Ms: 900, firstTokenP95Ms: 2100, totalP50Ms: 4000, totalP95Ms: 9000,
      cpuMs: 360_000, bytesOut: 1_000, keywordAnswers: 7, hybridAnswers: 3, rejected: 6,
      idsRemoved: 2,
    },
  ],
  clients: [{ clientId: 'dental-clinic', answers: 15, answered: 11, refused: 2, failed: 2, costUsd: 0.111, costPerAnswer: 0.0101, idsRemoved: 3 }],
};

async function setup(who: string | null, admin: unknown = ADMIN) {
  await configure(admin);
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([adminTokenInterceptor])),
      provideHttpClientTesting(),
      AdminApi,
      { provide: AdminAuth, useValue: new FakeAuth(who) },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(AdminPage);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return { http, fixture, el: fixture.nativeElement as HTMLElement, auth: TestBed.inject(AdminAuth) as FakeAuth };
}

const settle = async (fixture: { detectChanges(): void; whenStable(): Promise<unknown> }) => {
  await fixture.whenStable();
  fixture.detectChanges();
};

describe('admin page', () => {
  afterEach(() => configure(null));

  it('signed-out admin route shows sign in', async () => {
    const { el, auth } = await setup(null);
    expect(el.textContent).toContain('Sign in with your Microsoft account');
    el.querySelector('button')!.click();
    expect(auth.signIns).toBe(1);
  });

  it('admin disabled in config shows not available', async () => {
    const { el } = await setup(null, null);
    expect(el.textContent).toContain('not available');
    expect(el.querySelector('button')).toBeNull();
  });

  it('403 shows "this account is not the admin"', async () => {
    const { http, fixture, el } = await setup('me@example.test');
    http.expectOne('/api/admin/usage?days=30').flush({}, { status: 403, statusText: 'Forbidden' });
    await settle(fixture);
    expect(el.textContent).toContain('This account is not the admin.');
  });

  it('token is attached only to /api/admin requests', async () => {
    await configure(ADMIN);
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([adminTokenInterceptor])),
        provideHttpClientTesting(),
        { provide: AdminAuth, useValue: new FakeAuth('me@example.test') },
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    const client = TestBed.inject(HttpClient);
    client.get('/api/admin/usage').subscribe();
    client.get('/api/clients').subscribe();
    client.get('https://other.example.test/api/admin/usage').subscribe();
    await Promise.resolve();
    await new Promise((r) => setTimeout(r));
    expect(http.expectOne('/api/admin/usage').request.headers.get('Authorization')).toBe('Bearer tok-123');
    expect(http.expectOne('/api/clients').request.headers.has('Authorization')).toBe(false);
    expect(http.expectOne('https://other.example.test/api/admin/usage').request.headers.has('Authorization')).toBe(false);
  });

  it('usage renders today vs cap, per-day and per-client tables', async () => {
    const { http, fixture, el } = await setup('me@example.test');
    http.expectOne('/api/admin/usage?days=30').flush(usage);
    await settle(fixture);
    const text = el.textContent!.replace(/\s+/g, ' ');
    expect(text).toContain('Model cost: $0.031 of $0.25, 12%');
    expect(text).toContain('rate-limit: 4');
    expect(text).toContain('Neon wakes2');
    expect(text).toContain('IDs removed1');
    const [days, clients] = Array.from(el.querySelectorAll('table'));
    const cells = (t: Element) => Array.from(t.querySelectorAll('tbody tr:first-child > *')).map((c) => c.textContent!.trim());
    expect(cells(days)).toEqual([
      '2026-12-16', '10', '8', '1', '1', '0', '$0.0800', '$0.0100', '900 ms / 2100 ms', '4000 ms / 9000 ms', '10%', '0%', '7 / 3', '6', '2',
    ]);
    expect(cells(clients)).toEqual(['dental-clinic', '15', '11', '2', '2', '$0.1110', '$0.0101', '3']);
  });

  it('quota meters show the 80% line', async () => {
    const { http, fixture, el } = await setup('me@example.test');
    http.expectOne('/api/admin/usage?days=30').flush(usage);
    await settle(fixture);
    const text = el.textContent!.replace(/\s+/g, ' ');
    expect(text).toContain('CPU time (F1): 30.0 of 60 min, 50%');
    expect(text).toContain('Data sent (F1): 78.8 of 165 MB, 48%');
    const lines = Array.from(el.querySelectorAll<HTMLElement>('[data-testid="guard-line"]'));
    expect(lines.length).toBe(2);
    expect(lines.map((l) => l.style.left)).toEqual(['80%', '80%']);
  });
});
