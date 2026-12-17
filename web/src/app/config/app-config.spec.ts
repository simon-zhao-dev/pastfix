import { apiUrl } from '../api/api-url';
import { loadRuntimeConfig, runtimeConfig } from './app-config';

const respond = (body: unknown, status = 200): typeof fetch => () =>
  Promise.resolve(new Response(JSON.stringify(body), { status }));

describe('runtime config', () => {
  afterEach(() => loadRuntimeConfig(respond({ apiBaseUrl: '' })));

  it('apiUrl prefixes the configured base', async () => {
    await loadRuntimeConfig(respond({ apiBaseUrl: 'https://api.example.test/', coldStartSeconds: 12, admin: null }));
    expect(apiUrl('/api/health')).toBe('https://api.example.test/api/health');
    expect(apiUrl('/api/clients/{clientId}/answers', { clientId: 'a b' })).toBe(
      'https://api.example.test/api/clients/a%20b/answers',
    );
    expect(runtimeConfig().coldStartSeconds).toBe(12);
  });

  it('keeps the same-origin defaults when config.json is missing or unreadable', async () => {
    await loadRuntimeConfig(respond({}, 404));
    expect(apiUrl('/api/health')).toBe('/api/health');
    await loadRuntimeConfig(() => Promise.reject(new TypeError('offline')));
    expect(apiUrl('/api/health')).toBe('/api/health');
    expect(runtimeConfig().coldStartSeconds).toBeNull();
  });
});
