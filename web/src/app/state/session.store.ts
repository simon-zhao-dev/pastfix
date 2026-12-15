import { httpResource } from '@angular/common/http';
import { computed, Injectable, signal } from '@angular/core';
import { apiUrl } from '../api/api-url';
import type { ClientInfo, HealthResponse, SearchMode } from '../api/api-client';

export const SEARCH_MODE_KEY = 'pastfix.searchMode';

const MODES: readonly SearchMode[] = ['keyword', 'hybrid'];

/**
 * What the whole app shares: the client list, the server's health (which says which search modes it can run) and the
 * user's chosen search mode. The choice is kept in localStorage; until the user picks one the server's default
 * applies, and a stored mode the server no longer offers is ignored rather than failing every search.
 */
@Injectable({ providedIn: 'root' })
export class SessionStore {
  readonly clients = httpResource<ClientInfo[]>(() => apiUrl('/api/clients'));
  readonly health = httpResource<HealthResponse>(() => apiUrl('/api/health'));

  private readonly stored = signal<SearchMode | null>(readStoredMode());

  readonly availableModes = computed<SearchMode[]>(() => {
    const health = this.health.hasValue() ? this.health.value() : undefined;
    return health ? MODES.filter((mode) => health.searchModes.includes(mode)) : [];
  });

  /** The mode to search with: the stored choice if the server offers it, else the server's default. */
  readonly searchMode = computed<SearchMode>(() => {
    const stored = this.stored();
    if (stored && this.availableModes().includes(stored)) {
      return stored;
    }
    return this.health.hasValue() ? this.health.value().searchMode : 'keyword';
  });

  setSearchMode(mode: SearchMode): void {
    if (!this.availableModes().includes(mode)) {
      return;
    }
    this.stored.set(mode);
    try {
      localStorage.setItem(SEARCH_MODE_KEY, mode);
    } catch {
      // Storage can be blocked (private mode); the choice then lasts for this visit only.
    }
  }

  clientName(clientId: string): string | undefined {
    return this.clients.hasValue() ? this.clients.value().find((c) => c.id === clientId)?.name : undefined;
  }
}

function readStoredMode(): SearchMode | null {
  try {
    const value = localStorage.getItem(SEARCH_MODE_KEY);
    return MODES.find((mode) => mode === value) ?? null;
  } catch {
    return null;
  }
}
