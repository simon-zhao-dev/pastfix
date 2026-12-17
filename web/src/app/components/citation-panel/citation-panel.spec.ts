import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import type { ClientInfo, HealthResponse, SectionResult, SourceRef, Ticket } from '../../api/api-client';
import { routes } from '../../app.routes';
import { ChatStore } from '../../state/chat.store';
import { CitationPanel } from './citation-panel';

const runbook: SourceRef = {
  id: 'outlook-sync#quick-checks',
  kind: 'runbook',
  title: 'Outlook sync and mailbox issues',
  section: 'Quick checks',
  runbookId: 'outlook-sync',
};
const ticket: SourceRef = { id: 'DC-1042', kind: 'ticket', title: 'Mailbox stuck syncing', ticketId: 'DC-1042' };

const ticketBody: Ticket = {
  ticketId: 'DC-1042',
  clientId: 'acme',
  opened: '2025-03-04',
  title: 'Mailbox stuck syncing',
  description: 'Outlook shows Updating inbox forever.',
  resolution: 'Recreated the profile.',
  category: 'Email',
};
const sectionBody: SectionResult = {
  runbookId: 'outlook-sync',
  title: 'Outlook sync and mailbox issues',
  section: 'Quick checks',
  text: 'Check the cached mode setting first.',
  path: 'runbooks/outlook-sync.md',
};

function panel(clientId: string, source: SourceRef) {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(CitationPanel);
  fixture.componentRef.setInput('clientId', clientId);
  fixture.componentRef.setInput('source', source);
  fixture.detectChanges();
  return { fixture, http, el: fixture.nativeElement as HTMLElement };
}

describe('CitationPanel', () => {
  it('loads a ticket for the current client and shows its fields', async () => {
    const { fixture, http, el } = panel('acme', ticket);
    http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
    await fixture.whenStable();
    const text = el.textContent!;
    for (const part of ['Mailbox stuck syncing', '2025-03-04', 'Email', 'Updating inbox forever.', 'Recreated the profile.']) {
      expect(text).toContain(part);
    }
  });

  it('loads a runbook section by slug', async () => {
    const { fixture, http, el } = panel('acme', runbook);
    http.expectOne('/api/clients/acme/runbooks/outlook-sync?section=quick-checks').flush(sectionBody);
    await fixture.whenStable();
    expect(el.textContent).toContain('Outlook sync and mailbox issues');
    expect(el.textContent).toContain('Quick checks');
    expect(el.textContent).toContain('Check the cached mode setting first.');
  });

  it('shows the problem detail when the source is not found', async () => {
    const { fixture, http, el } = panel('acme', ticket);
    http
      .expectOne('/api/clients/acme/tickets/DC-1042')
      .flush({ title: 'Not Found', status: 404, detail: "Ticket 'DC-1042' was not found." }, { status: 404, statusText: 'Not Found' });
    await fixture.whenStable();
    fixture.detectChanges();
    expect(el.querySelector('[role=alert]')!.textContent).toContain("Ticket 'DC-1042' was not found.");
  });

  it('is a non-modal dialog named by its heading, and focuses the heading', async () => {
    const { fixture, http, el } = panel('acme', ticket);
    http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
    await fixture.whenStable();
    const aside = el.querySelector('aside')!;
    const heading = el.querySelector('h2')!;
    expect(aside.getAttribute('role')).toBe('dialog');
    expect(aside.getAttribute('aria-modal')).toBe('false');
    expect(aside.getAttribute('aria-labelledby')).toBe(heading.id);
    expect(heading.getAttribute('tabindex')).toBe('-1');
    expect(document.activeElement).toBe(heading);
  });

  it('emits closed on Escape and on the Close button', async () => {
    const { fixture, http, el } = panel('acme', ticket);
    http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
    await fixture.whenStable();
    const closed: boolean[] = [];
    fixture.componentInstance.closed.subscribe((restore) => closed.push(restore));
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })); // focus is on the heading
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true, isComposing: true }));
    el.querySelector<HTMLButtonElement>('button')!.click();
    expect(closed).toEqual([true, true]);
  });
});

describe('CitationPanel Escape focus', () => {
  it('asks to restore focus when focus is on nothing, but not when it is on a control outside', async () => {
    const { fixture, http } = panel('acme', ticket);
    http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
    await fixture.whenStable();
    const closed: boolean[] = [];
    fixture.componentInstance.closed.subscribe((restore) => closed.push(restore));
    // Clicking plain text in the panel moves focus to the body.
    (document.activeElement as HTMLElement).blur();
    expect(document.activeElement).toBe(document.body);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    const outside = document.createElement('button');
    document.body.appendChild(outside);
    outside.focus();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    outside.remove();
    expect(closed).toEqual([true, false]);
  });
});

describe('CitationPanel in the chat page', () => {
  beforeEach(() => localStorage.clear());

  async function openChat() {
    TestBed.configureTestingModule({
      providers: [provideRouter(routes, withComponentInputBinding()), provideHttpClient(), provideHttpClientTesting()],
    });
    const http = TestBed.inject(HttpTestingController);
    const harness = await RouterTestingHarness.create('/clients/acme');
    const clients: ClientInfo[] = [
      { id: 'acme', name: 'Acme Dental', description: null },
      { id: 'birch', name: 'Birch Law', description: null },
    ];
    const health: HealthResponse = {
      status: 'ok', clients: 2, searchMode: 'keyword', searchModes: ['keyword', 'hybrid'], embeddingModel: null, answers: true,
      pausedUntil: null, pauseReason: null, challenge: false,
    };
    http.expectOne('/api/health').flush(health);
    harness.detectChanges();
    http.expectOne('/api/clients').flush(clients);
    await harness.fixture.whenStable();
    const store = harness.routeDebugElement!.injector.get(ChatStore);
    store.turns.set([
      {
        id: 1, question: 'How?', mode: 'keyword', sources: [runbook, ticket],
        text: 'See [DC-1042].', citations: new Set(['DC-1042']), status: 'done',
        usage: null, dropped: 0, truncated: false, errorMessage: null,
      },
    ]);
    harness.detectChanges();
    return { harness, http, store, el: harness.routeNativeElement! };
  }

  it('opens from a chip, closes on Esc and returns focus to the chip', async () => {
    const { harness, http, el } = await openChat();
    const chip = el.querySelector<HTMLButtonElement>('button.cite')!;
    chip.focus();
    chip.click();
    harness.detectChanges();
    http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
    await harness.fixture.whenStable();
    harness.detectChanges();
    expect(el.querySelector('aside h2')!.textContent).toContain('Mailbox stuck syncing');
    expect(document.activeElement).toBe(el.querySelector('aside h2'));

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    harness.detectChanges();
    expect(el.querySelector('aside')).toBeNull();
    expect(document.activeElement).toBe(chip);
  });

  it('opens from the source list and returns focus to that item', async () => {
    const { harness, http, el } = await openChat();
    const item = el.querySelectorAll<HTMLButtonElement>('app-source-list button')[0];
    item.focus();
    item.click();
    harness.detectChanges();
    http.expectOne('/api/clients/acme/runbooks/outlook-sync?section=quick-checks').flush(sectionBody);
    await harness.fixture.whenStable();
    harness.detectChanges();
    el.querySelector<HTMLButtonElement>('aside button')!.click();
    harness.detectChanges();
    expect(el.querySelector('aside')).toBeNull();
    expect(document.activeElement).toBe(item);
  });

  it('returns focus to the opener of the source shown after switching sources', async () => {
    for (const close of [
      () => document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' })),
      (el: HTMLElement) => el.querySelector<HTMLButtonElement>('aside button')!.click(),
    ]) {
      const { harness, http, el } = await openChat();
      const chip = el.querySelector<HTMLButtonElement>('button.cite')!;
      const item = el.querySelectorAll<HTMLButtonElement>('app-source-list button')[0];
      chip.focus();
      chip.click();
      harness.detectChanges();
      http.expectOne('/api/clients/acme/tickets/DC-1042').flush(ticketBody);
      await harness.fixture.whenStable();
      harness.detectChanges();
      item.focus();
      item.click();
      harness.detectChanges();
      http.expectOne('/api/clients/acme/runbooks/outlook-sync?section=quick-checks').flush(sectionBody);
      await harness.fixture.whenStable();
      harness.detectChanges();
      close(el);
      harness.detectChanges();
      expect(el.querySelector('aside')).toBeNull();
      expect(document.activeElement).toBe(item);
      TestBed.resetTestingModule();
    }
  });

  it('Esc from the composer closes the panel and leaves focus in the textarea', async () => {
    const { harness, store, el } = await openChat();
    store.openSource.set(ticket);
    harness.detectChanges();
    const textarea = el.querySelector<HTMLTextAreaElement>('textarea')!;
    textarea.focus();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    harness.detectChanges();
    expect(el.querySelector('aside')).toBeNull();
    expect(document.activeElement).toBe(textarea);
  });

  it('closes when the client changes', async () => {
    const { harness, store, el } = await openChat();
    store.openSource.set(ticket);
    harness.detectChanges();
    expect(el.querySelector('aside')).not.toBeNull();
    store.setClient('birch');
    harness.detectChanges();
    expect(el.querySelector('aside')).toBeNull();
  });
});
