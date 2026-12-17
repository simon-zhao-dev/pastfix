import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { Routes } from '@angular/router';
import { runtimeConfig } from '../config/app-config';
import { AdminApi } from './admin-api';
import { AdminAuth, MsalAdminAuth } from './admin-auth';
import { AdminPage } from './admin-page';
import { adminTokenInterceptor } from './admin-token.interceptor';

/** Everything MSAL-related is provided here, so it loads with this chunk and nowhere else. */
export const adminRoutes: Routes = [
  {
    path: '',
    component: AdminPage,
    title: 'PastFix: usage',
    providers: [
      provideHttpClient(withInterceptors([adminTokenInterceptor])),
      AdminApi,
      {
        provide: AdminAuth,
        useFactory: () => {
          const admin = runtimeConfig().admin;
          return admin ? new MsalAdminAuth(admin) : null;
        },
      },
    ],
  },
];
