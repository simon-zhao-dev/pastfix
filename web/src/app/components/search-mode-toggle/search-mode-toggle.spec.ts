import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import type { HealthResponse } from '../../api/api-client';
import { SearchModeToggle } from './search-mode-toggle';

const healthy: HealthResponse = {
  status: 'ok',
  clients: 5,
  searchMode: 'keyword',
  searchModes: ['keyword'],
  embeddingModel: null,
  answers: true,
  pausedUntil: null,
  pauseReason: null,
  challenge: false,
};

function setup() {
  localStorage.clear();
  TestBed.configureTestingModule({ providers: [provideHttpClient(), provideHttpClientTesting()] });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(SearchModeToggle);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  return {
    http,
    fixture,
    hint: () => el.querySelector('#hybrid-off-hint')?.textContent?.trim() ?? null,
    hybrid: () => el.querySelector<HTMLInputElement>('input[value="hybrid"]')!,
  };
}

describe('SearchModeToggle', () => {
  it('says hybrid is off when the server offers only keyword', () => {
    const page = setup();
    page.http.expectOne('/api/health').flush(healthy); // searchModes: ['keyword']
    page.fixture.detectChanges();
    expect(page.hybrid().disabled).toBe(true);
    expect(page.hint()).toBe('Hybrid search is off on this server.');
    expect(page.hybrid().getAttribute('aria-describedby')).toBe('hybrid-off-hint');
  });

  it('shows no hint while health is still being checked', () => {
    const page = setup();
    expect(page.hybrid().disabled).toBe(true);
    expect(page.hint()).toBeNull();
  });

  it('shows no hint when the server offers hybrid', () => {
    const page = setup();
    page.http.expectOne('/api/health').flush({ ...healthy, searchModes: ['keyword', 'hybrid'], embeddingModel: 'qwen/qwen3-embedding-8b' });
    page.fixture.detectChanges();
    expect(page.hybrid().disabled).toBe(false);
    expect(page.hint()).toBeNull();
    expect(page.hybrid().hasAttribute('aria-describedby')).toBe(false);
  });
});
