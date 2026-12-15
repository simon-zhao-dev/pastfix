import { Component, inject } from '@angular/core';
import type { SearchMode } from '../../api/api-client';
import { SessionStore } from '../../state/session.store';

/** Keyword | Hybrid as a native radio group: arrow keys move, Tab leaves, hybrid is disabled if the server lacks it. */
@Component({
  selector: 'app-search-mode-toggle',
  templateUrl: './search-mode-toggle.html',
  styleUrl: './search-mode-toggle.css',
})
export class SearchModeToggle {
  protected readonly session = inject(SessionStore);
  protected readonly modes: { value: SearchMode; label: string }[] = [
    { value: 'keyword', label: 'Keyword' },
    { value: 'hybrid', label: 'Hybrid' },
  ];

  protected select(mode: SearchMode): void {
    this.session.setSearchMode(mode);
  }
}
