import { Component, input, output } from '@angular/core';
import type { SourceRef } from '../../api/api-client';
import { sourceLabel } from '../answer-view/source-label';

/** The sources that were sent to the model, each a button that opens it; the ones the answer cited are marked. */
@Component({
  selector: 'app-source-list',
  template: `
    <ul>
      @for (source of sources(); track source.id) {
        <li>
          <button type="button" (click)="choose($event, source)">
            {{ label(source) }}: {{ source.title }}@if (source.section) {, {{ source.section }}}
          </button>
          @if (cited().has(source.id)) {
            <strong class="cited">(cited)</strong>
          }
        </li>
      }
    </ul>
  `,
  styles: `
    ul { margin: 0.25rem 0; padding-left: 1.25rem; color: var(--muted); font-size: 0.9rem; }
    .cited { color: var(--text); }
    button { font: inherit; color: var(--accent); background: none; border: 0; padding: 0; text-align: left; text-decoration: underline; cursor: pointer; }
  `,
})
export class SourceList {
  readonly sources = input.required<readonly SourceRef[]>();
  readonly cited = input<ReadonlySet<string>>(new Set());
  readonly open = output<SourceRef>();
  protected readonly label = sourceLabel;

  protected choose(event: Event, source: SourceRef): void {
    // Safari doesn't focus a button on click; the page returns focus to the opener, so make it the focused element.
    (event.currentTarget as HTMLElement).focus();
    this.open.emit(source);
  }
}
