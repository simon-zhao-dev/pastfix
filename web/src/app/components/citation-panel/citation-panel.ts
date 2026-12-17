import { HttpErrorResponse, httpResource } from '@angular/common/http';
import { afterRenderEffect, Component, computed, ElementRef, inject, input, output, viewChild } from '@angular/core';
import type { ProblemDetails, SectionResult, SourceRef, Ticket } from '../../api/api-client';
import { apiUrl } from '../../api/api-url';
import { ApiStatusStore } from '../../state/api-status.store';

let nextId = 0;

/**
 * Shows the text of one cited source beside the answer. It is a non-modal dialog: the page stays usable, focus moves
 * to the heading when it opens, and Esc or the Close button asks the page to close it (the page returns focus to
 * whatever opened it). It loads by the client it is given, which the page takes from the chat store, so a source is
 * never requested for another client than the chat is about.
 */
@Component({
  selector: 'app-citation-panel',
  templateUrl: './citation-panel.html',
  styleUrl: './citation-panel.css',
  host: { '(document:keydown.escape)': 'onEscape($event)' },
})
export class CitationPanel {
  readonly clientId = input.required<string>();
  readonly source = input.required<SourceRef>();
  /**
   * Emits whether focus should go back to the opener. Close always does; Esc does when focus was inside the
   * panel or on nothing (the body, after a click on plain text), but not when it was on another control, so Esc
   * while typing in the composer closes the panel without pulling the user out of the textarea.
   */
  readonly closed = output<boolean>();
  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly status = inject(ApiStatusStore);

  protected readonly headingId = `citation-panel-heading-${nextId++}`;
  private readonly heading = viewChild.required<ElementRef<HTMLElement>>('heading');

  protected readonly ticket = httpResource<Ticket>(() => {
    const source = this.source();
    return source.kind === 'ticket' && !this.status.searchPaused()
      ? apiUrl('/api/clients/{clientId}/tickets/{ticketId}', {
          clientId: this.clientId(),
          ticketId: source.ticketId ?? source.id,
        })
      : undefined;
  });

  protected readonly section = httpResource<SectionResult>(() => {
    const source = this.source();
    if (source.kind !== 'runbook' || this.status.searchPaused()) {
      return undefined;
    }
    // A runbook source's ID is "runbook-id#section-slug"; the route takes the slug as ?section=.
    const [runbookId, slug] = source.id.split('#');
    const url = apiUrl('/api/clients/{clientId}/runbooks/{runbookId}', {
      clientId: this.clientId(),
      runbookId: source.runbookId ?? runbookId,
    });
    return slug ? `${url}?section=${encodeURIComponent(slug)}` : url;
  });

  private readonly active = computed(() => (this.source().kind === 'ticket' ? this.ticket : this.section));
  protected readonly loading = computed(() => this.active().isLoading());
  protected readonly errorMessage = computed(() => {
    if (this.status.searchPaused() && this.active().value() === undefined) {
      return 'The demo is resting, so sources can not be opened right now.';
    }
    const error = this.active().error();
    if (!error) {
      return null;
    }
    const problem = error instanceof HttpErrorResponse ? (error.error as ProblemDetails | null) : null;
    return problem?.detail ?? "Couldn't load this source. Close the panel and try again.";
  });

  protected onEscape(event: Event): void {
    const key = event as KeyboardEvent;
    if (key.defaultPrevented || key.isComposing) {
      return;
    }
    const active = document.activeElement;
    const onNothing = !active || active === document.body || active === document.documentElement;
    this.closed.emit(onNothing || this.host.nativeElement.contains(active));
  }

  constructor() {
    // Runs after each render in which the source changed, so a second source opened while the panel is already
    // showing also moves focus to the (new) heading.
    afterRenderEffect(() => {
      this.source();
      this.heading().nativeElement.focus();
    });
  }
}
