import { Component, computed, inject } from '@angular/core';
import type { SearchMode } from '../../api/api-client';
import { SessionStore } from '../../state/session.store';

/**
 * Keyword | Hybrid as a native radio group: arrow keys move, Tab leaves, hybrid is disabled if the server lacks it, with
 * a hint saying so (the public demo is keyword-only), so the greyed-out option doesn't look broken.
 */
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

  /** Health has answered and the server doesn't offer hybrid (not while it is still being checked). */
  protected readonly hybridOff = computed(() => this.session.health.hasValue() && !this.session.availableModes().includes('hybrid'));

  protected select(mode: SearchMode): void {
    this.session.setSearchMode(mode);
  }
}
