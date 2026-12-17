import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { SourceRef } from '../../api/api-client';
import { SearchFallback } from './search-fallback';

const runbookHit = { runbookId: 'outlook', title: 'Outlook sync', section: 'Quick checks', excerpt: 'x', path: 'p', score: 1 };
const ticketHit = { ticketId: 'DC-1042', title: 'Mailbox stuck', opened: 'd', category: 'c', description: 'd', resolution: 'r', score: 1 };
const q = 'How%20do%20I%20fix%20Outlook%20sync%3F&max=3&mode=keyword';

function setup() {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(SearchFallback);
  fixture.componentRef.setInput('clientId', 'dental-clinic');
  fixture.componentRef.setInput('question', 'How do I fix Outlook sync?');
  const opened: SourceRef[] = [];
  fixture.componentInstance.open.subscribe((s) => opened.push(s));
  fixture.detectChanges();
  TestBed.tick();
  return { http, fixture, opened, el: fixture.nativeElement as HTMLElement };
}

describe('SearchFallback', () => {
  it('searches this client in keyword mode and lists runbook sections and tickets', async () => {
    const { http, fixture, opened, el } = setup();
    http.expectOne(`/api/clients/dental-clinic/runbooks/search?q=${q}`).flush([runbookHit]);
    http.expectOne(`/api/clients/dental-clinic/tickets/search?q=${q}`).flush([ticketHit]);
    await Promise.resolve();
    TestBed.tick();
    fixture.detectChanges();

    expect(el.querySelector('h3')?.textContent).toBe('Search results instead');
    const buttons = Array.from(el.querySelectorAll('button'));
    expect(buttons.map((b) => b.textContent?.replace(/\s+/g, ' ').trim())).toEqual([
      'Quick checks: Outlook sync, Quick checks',
      'DC-1042: Mailbox stuck',
    ]);
    buttons[1].click();
    expect(opened[0]).toMatchObject({ id: 'DC-1042', kind: 'ticket', ticketId: 'DC-1042' });
    buttons[0].click();
    expect(opened[1]).toMatchObject({ id: 'outlook#Quick checks', kind: 'runbook', runbookId: 'outlook' });
  });

  it('says so when keyword search fails or finds nothing', async () => {
    const { http, fixture, el } = setup();
    http.expectOne(`/api/clients/dental-clinic/runbooks/search?q=${q}`).flush([]);
    http.expectOne(`/api/clients/dental-clinic/tickets/search?q=${q}`).flush('', { status: 500, statusText: 'x' });
    await Promise.resolve();
    TestBed.tick();
    fixture.detectChanges();
    expect(el.textContent).toContain('Keyword search could not be reached.');
  });
});
