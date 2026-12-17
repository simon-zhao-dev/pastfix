import { httpResource } from '@angular/common/http';
import { Component, computed, input, output } from '@angular/core';
import type { RunbookHit, SourceRef, TicketHit } from '../../api/api-client';
import { apiUrl } from '../../api/api-url';
import { SourceList } from '../source-list/source-list';

const RESULTS = 3;

/**
 * The top keyword results (runbook sections and tickets) for a question whose answer was limited, each opening in
 * the citation panel. Keyword search costs nothing, so it still helps when the model can't be asked.
 */
@Component({
  selector: 'app-search-fallback',
  imports: [SourceList],
  template: `
    <h3>Search results instead</h3>
    @if (loading()) {
      <p class="status">Searching...</p>
    } @else if (failed()) {
      <p class="status">Keyword search could not be reached.</p>
    } @else if (sources().length > 0) {
      <app-source-list [sources]="sources()" (open)="open.emit($event)" />
    } @else {
      <p class="status">No keyword results for this question.</p>
    }
  `,
  styles: `
    h3 { font-size: 1rem; margin: 0.75rem 0 0.25rem; }
    .status { color: var(--muted); font-size: 0.9rem; margin: 0.25rem 0; }
  `,
})
export class SearchFallback {
  readonly clientId = input.required<string>();
  readonly question = input.required<string>();
  readonly open = output<SourceRef>();

  private readonly query = computed(() => `?q=${encodeURIComponent(this.question())}&max=${RESULTS}&mode=keyword`);
  private readonly runbooks = httpResource<RunbookHit[]>(
    () => apiUrl('/api/clients/{clientId}/runbooks/search', { clientId: this.clientId() }) + this.query(),
  );
  private readonly tickets = httpResource<TicketHit[]>(
    () => apiUrl('/api/clients/{clientId}/tickets/search', { clientId: this.clientId() }) + this.query(),
  );

  protected readonly loading = computed(() => this.runbooks.isLoading() || this.tickets.isLoading());
  protected readonly failed = computed(() => !!this.runbooks.error() || !!this.tickets.error());
  protected readonly sources = computed<SourceRef[]>(() => [
    ...(this.runbooks.hasValue() ? this.runbooks.value() : []).map((r) => ({
      id: `${r.runbookId}#${r.section}`,
      kind: 'runbook' as const,
      title: r.title,
      section: r.section,
      runbookId: r.runbookId,
    })),
    ...(this.tickets.hasValue() ? this.tickets.value() : []).map((t) => ({
      id: t.ticketId,
      kind: 'ticket' as const,
      title: t.title,
      ticketId: t.ticketId,
    })),
  ]);
}
