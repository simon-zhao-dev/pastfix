import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { HealthResponse } from '../api/api-client';
import { SEARCH_MODE_KEY, SessionStore } from './session.store';

const keywordOnly: HealthResponse = {
  status: 'ok',
  clients: 5,
  searchMode: 'keyword',
  searchModes: ['keyword'],
  embeddingModel: null,
  answers: false,
  pausedUntil: null,
  pauseReason: null,
  challenge: false,
};
const both: HealthResponse = { ...keywordOnly, searchMode: 'hybrid', searchModes: ['keyword', 'hybrid'] };

async function createStore(health: HealthResponse) {
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const store = TestBed.inject(SessionStore);
  const http = TestBed.inject(HttpTestingController);
  TestBed.tick();
  http.expectOne('/api/health').flush(health);
  TestBed.tick(); // the client list is requested once health has answered
  http.expectOne('/api/clients').flush([]);
  await Promise.resolve();
  TestBed.tick();
  return store;
}

describe('SessionStore', () => {
  beforeEach(() => localStorage.clear());

  it("uses the server's default mode until the user chooses", async () => {
    const store = await createStore(both);
    expect(store.searchMode()).toBe('hybrid');
  });

  it('persists the chosen mode and reads it back in a new session', async () => {
    const first = await createStore(both);
    first.setSearchMode('keyword');
    expect(first.searchMode()).toBe('keyword');
    expect(localStorage.getItem(SEARCH_MODE_KEY)).toBe('keyword');

    TestBed.resetTestingModule();
    const second = await createStore(both);
    expect(second.searchMode()).toBe('keyword');
  });

  it('offers hybrid only when the server has it', async () => {
    const store = await createStore(keywordOnly);
    expect(store.availableModes()).toEqual(['keyword']);
  });

  it('ignores a stored hybrid choice the server cannot serve, and refuses to set it', async () => {
    localStorage.setItem(SEARCH_MODE_KEY, 'hybrid');
    const store = await createStore(keywordOnly);
    expect(store.searchMode()).toBe('keyword');

    store.setSearchMode('hybrid');
    expect(store.searchMode()).toBe('keyword');
    expect(localStorage.getItem(SEARCH_MODE_KEY)).toBe('hybrid'); // untouched: only a valid choice is written
  });
});
