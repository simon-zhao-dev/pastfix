import { ApplicationConfig, inject, Injector, provideAppInitializer, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideHttpClient } from '@angular/common/http';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { routes } from './app.routes';
import { loadRuntimeConfig } from './config/app-config';
import { ApiStatusStore } from './state/api-status.store';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideHttpClient(),
    // config.json first, then the health check starts (not awaited: a cold server must not hold the page).
    provideAppInitializer(async () => {
      const injector = inject(Injector);
      await loadRuntimeConfig();
      injector.get(ApiStatusStore);
    }),
    provideRouter(routes, withComponentInputBinding()),
  ],
};
