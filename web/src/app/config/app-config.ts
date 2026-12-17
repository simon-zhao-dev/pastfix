/** Settings read from `config.json` when the app starts, so one build can point at any API (and be re-pointed without a rebuild). */
export interface AdminConfig {
  /** The Entra tenant (directory) ID the admin signs in to. */
  tenantId: string;
  /** The client ID of the `PastFix Admin SPA` app registration. */
  clientId: string;
  /** The API scope to request, e.g. `api://<api-client-id>/Admin.Read`. */
  apiScope: string;
}

export interface RuntimeConfig {
  /** Prefixed to every API path; "" means the same origin (the dev proxy, or the host's own routing). */
  apiBaseUrl: string;
  /** The measured median cold start in seconds, or null when not measured. */
  coldStartSeconds: number | null;
  /** Null when the admin page is off. */
  admin: AdminConfig | null;
  /** The Turnstile widget's site key (not secret), or null: no widget is shown and its script is never loaded. */
  turnstileSiteKey: string | null;
}

const text = (value: unknown): value is string => typeof value === 'string' && value.trim() !== '';

/** The admin settings when all three are present; anything else (missing, partial) means the admin page is off. */
function parseAdmin(value: unknown): AdminConfig | null {
  const a = (value ?? {}) as Partial<Record<keyof AdminConfig, unknown>>;
  return text(a.tenantId) && text(a.clientId) && text(a.apiScope)
    ? { tenantId: a.tenantId, clientId: a.clientId, apiScope: a.apiScope }
    : null;
}

let current: RuntimeConfig = { apiBaseUrl: '', coldStartSeconds: null, admin: null, turnstileSiteKey: null };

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
        admin: parseAdmin(loaded.admin),
        turnstileSiteKey: text(loaded.turnstileSiteKey) ? loaded.turnstileSiteKey : null,
      };
    }
  } catch {
    // Keep the defaults.
  }
}
