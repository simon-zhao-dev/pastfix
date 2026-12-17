import { HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { from, switchMap } from 'rxjs';
import { apiUrl } from '../api/api-url';
import { AdminAuth } from './admin-auth';

/** Adds the bearer token to `/api/admin` requests and to nothing else. */
export const adminTokenInterceptor: HttpInterceptorFn = (request, next) => {
  const adminBase = apiUrl('/api/admin/usage').replace(/usage$/, '');
  if (!request.url.startsWith(adminBase)) return next(request);
  const auth = inject(AdminAuth);
  return from(auth.token()).pipe(
    switchMap((token) =>
      next(token ? request.clone({ setHeaders: { Authorization: `Bearer ${token}` } }) : request),
    ),
  );
};
