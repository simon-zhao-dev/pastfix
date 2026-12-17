import { HttpClient } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import type { components } from '../api/schema';
import { apiUrl } from '../api/api-url';

export type AdminUsage = components['schemas']['AdminUsageResponse'];
export type AdminToday = components['schemas']['AdminToday'];
export type AdminDay = components['schemas']['AdminDay'];
export type AdminClient = components['schemas']['AdminClient'];

/** The admin routes; the token is added by `adminTokenInterceptor`. */
@Injectable()
export class AdminApi {
  private readonly http = inject(HttpClient);

  usage(days = 30) {
    return this.http.get<AdminUsage>(`${apiUrl('/api/admin/usage')}?days=${days}`);
  }
}
