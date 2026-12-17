/** Settings read from `config.json` when the app starts, so one build can point at any API (and be re-pointed without a rebuild). */
export interface RuntimeConfig {
  /** Prefixed to every API path; "" means the same origin (the dev proxy, or the host's own routing). */
  apiBaseUrl: string;
  /** The measured median cold start in seconds, or null when not measured. */
  coldStartSeconds: number | null;
  admin: unknown;
}

let current: RuntimeConfig = { apiBaseUrl: '', coldStartSeconds: null, admin: null };

export const runtimeConfig = (): RuntimeConfig => current;

/**
 * Loads `config.json` before anything calls the API (run by `provideAppInitializer`). A missing or unreadable file
 * keeps the defaults, which are the same-origin ones, so the dev proxy works without a file.
 */
export async function loadRuntimeConfig(fetchImpl: typeof fetch = (input, init) => fetch(input, init)): Promise<void> {
  try {
    const response = await fetchImpl('config.json', { cache: 'no-cache' });
    if (response.ok) {
      const loaded = (await response.json()) as Partial<RuntimeConfig>;
      current = {
        apiBaseUrl: typeof loaded.apiBaseUrl === 'string' ? loaded.apiBaseUrl.replace(/\/+$/, '') : '',
        coldStartSeconds: typeof loaded.coldStartSeconds === 'number' ? loaded.coldStartSeconds : null,
        admin: loaded.admin ?? null,
      };
    }
  } catch {
    // Keep the defaults.
  }
}
