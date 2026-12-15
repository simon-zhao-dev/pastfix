import { Component, input } from '@angular/core';
import type { SourceRef } from '../../api/api-client';
import { sourceLabel } from '../answer-view/source-label';

/** The sources that were sent to the model; the ones the answer cited are marked. */
@Component({
  selector: 'app-source-list',
  template: `
    <ul>
      @for (source of sources(); track source.id) {
        <li>
          {{ label(source) }}: {{ source.title }}@if (source.section) {, {{ source.section }}}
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
  `,
})
export class SourceList {
  readonly sources = input.required<readonly SourceRef[]>();
  readonly cited = input<ReadonlySet<string>>(new Set());
  protected readonly label = sourceLabel;
}
