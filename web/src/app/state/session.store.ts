import { httpResource } from '@angular/common/http';
import { computed, effect, inject, Injectable, signal } from '@angular/core';
import { apiUrl } from '../api/api-url';
import { ApiStatusStore } from './api-status.store';
import type { ClientInfo, HealthResponse, SearchMode } from '../api/api-client';

export const SEARCH_MODE_KEY = 'pastfix.searchMode';
export const CLIENTS_KEY = 'pastfix.clients';

const MODES: readonly SearchMode[] = ['keyword', 'hybrid'];

/**
 * What the whole app shares: the client list, the server's health (which says which search modes it can run) and the
 * user's chosen search mode. The choice is kept in localStorage; until the user picks one the server's default
 * applies, and a stored mode the server no longer offers is ignored rather than failing every search.
 */
@Injectable({ providedIn: 'root' })
export class SessionStore {
  readonly status = inject(ApiStatusStore);
  /** Requested once the API has answered health, so a cold start doesn't fail it. */
  readonly clients = httpResource<ClientInfo[]>(() => (this.status.ready() && !this.status.searchPaused() ? apiUrl('/api/clients') : undefined));
  /** The health `ApiStatusStore` fetched, shaped like a resource. */
  readonly health = {
    hasValue: () => this.status.health() !== null,
    value: () => this.status.health() as HealthResponse,
  };
  /** The loaded client list, else the last one seen (kept so the list still shows while the API is resting). */
  readonly clientList = computed<ClientInfo[] | null>(() => {
    if (this.clients.hasValue()) {
      return this.clients.value();
    }
    return this.clients.error() || this.status.state() === 'failed' || this.status.searchPaused() ? readStoredClients() : null;
  });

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

  constructor() {
    effect(() => {
      if (this.clients.hasValue()) {
        writeStored(CLIENTS_KEY, JSON.stringify(this.clients.value()));
      }
    });
  }

  setSearchMode(mode: SearchMode): void {
    if (!this.availableModes().includes(mode)) {
      return;
    }
    this.stored.set(mode);
    writeStored(SEARCH_MODE_KEY, mode);
  }

  clientName(clientId: string): string | undefined {
    return this.clientList()?.find((c) => c.id === clientId)?.name;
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

/** Storage can be blocked (private mode); a value then lasts for this visit only. */
function writeStored(key: string, value: string): void {
  try {
    localStorage.setItem(key, value);
  } catch {
    // Ignored on purpose.
  }
}

function readStoredClients(): ClientInfo[] | null {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(CLIENTS_KEY) ?? 'null');
    return Array.isArray(parsed) ? (parsed as ClientInfo[]) : null;
  } catch {
    return null;
  }
}
