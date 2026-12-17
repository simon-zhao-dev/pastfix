import { signal } from '@angular/core';
import {
  InteractionRequiredAuthError,
  PublicClientApplication,
  type AccountInfo,
} from '@azure/msal-browser';
import type { AdminConfig } from '../config/app-config';

/** What the admin page needs from sign-in. The real one is MSAL; tests give a fake, so nothing touches the network. */
export abstract class AdminAuth {
  /** The signed-in account's name, or null when signed out. */
  abstract readonly account: ReturnType<typeof signal<string | null>>;
  /** Finishes a sign-in redirect, if one is returning, and reads the cached account. */
  abstract init(): Promise<void>;
  /** Leaves for Microsoft's sign-in page (redirect flow). */
  abstract signIn(): Promise<void>;
  abstract signOut(): Promise<void>;
  /** An access token for the API's admin scope, or null when the page is leaving to sign in again. */
  abstract token(): Promise<string | null>;
}

/** MSAL with the redirect flow and a `sessionStorage` cache, so closing the tab signs out. */
export class MsalAdminAuth extends AdminAuth {
  readonly account = signal<string | null>(null);
  private readonly app: PublicClientApplication;
  private info: AccountInfo | null = null;

  constructor(private readonly config: AdminConfig) {
    super();
    this.app = new PublicClientApplication({
      auth: {
        clientId: config.clientId,
        authority: `https://login.microsoftonline.com/${config.tenantId}`,
        redirectUri: `${location.origin}/admin`,
        postLogoutRedirectUri: `${location.origin}/admin`,
      },
      cache: { cacheLocation: 'sessionStorage' },
    });
  }

  async init(): Promise<void> {
    await this.app.initialize();
    const result = await this.app.handleRedirectPromise();
    this.info = result?.account ?? this.app.getAllAccounts()[0] ?? null;
    this.account.set(this.info ? (this.info.name ?? this.info.username) : null);
  }

  async signIn(): Promise<void> {
    await this.app.loginRedirect({ scopes: [this.config.apiScope] });
  }

  async signOut(): Promise<void> {
    await this.app.logoutRedirect({ account: this.info ?? undefined });
  }

  async token(): Promise<string | null> {
    if (!this.info) return null;
    const request = { scopes: [this.config.apiScope], account: this.info };
    try {
      return (await this.app.acquireTokenSilent(request)).accessToken;
    } catch (error) {
      if (error instanceof InteractionRequiredAuthError) {
        await this.app.acquireTokenRedirect(request);
        return null;
      }
      throw error;
    }
  }
}
