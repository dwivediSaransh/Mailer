import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, catchError, map, of, startWith } from 'rxjs';

export interface DomainStatus {
  id: string;
  domain: string;
  status: string;
  lastCheckedAt: string | null;
  verifiedAt: string | null;
  driftDetected: boolean | null;
  routeDisabled: boolean | null;
}

export interface UsageTotals {
  acceptedEvents: number;
  rejectedEvents: number;
  suppressedEvents: number;
  totalEvents: number;
  distinctRecipients: number;
}

export interface UsagePage {
  totals: UsageTotals;
  totalsReconcile: boolean;
  items: readonly { periodDate: string; totals: UsageTotals }[];
}

export type PortalRead<T> =
  | { kind: 'idle' | 'loading' | 'empty' | 'denied' | 'unavailable' }
  | { kind: 'ready'; value: T };

export function readPortal<T>(
  request: Observable<T>,
  { isEmpty = () => false, missingAsEmpty = false }: { isEmpty?: (value: T) => boolean; missingAsEmpty?: boolean } = {},
): Observable<PortalRead<T>> {
  return request.pipe(
    map<T, PortalRead<T>>((value) => isEmpty(value) ? { kind: 'empty' } : { kind: 'ready', value }),
    catchError((error: unknown) => {
      if (error instanceof HttpErrorResponse) {
        if (error.status === 401 || error.status === 403) return of<PortalRead<T>>({ kind: 'denied' });
        if (error.status === 404 && missingAsEmpty) return of<PortalRead<T>>({ kind: 'empty' });
      }
      return of<PortalRead<T>>({ kind: 'unavailable' });
    }),
    startWith({ kind: 'loading' } as const),
  );
}

@Injectable({ providedIn: 'root' })
export class PortalApiService {
  private readonly http = inject(HttpClient);

  readDomain(id: string): Observable<PortalRead<DomainStatus>> {
    return readPortal(this.http.get<DomainStatus>(`/v1/portal/domains/${encodeURIComponent(id)}`), { missingAsEmpty: true });
  }

  readUsage(from: string, to: string): Observable<PortalRead<UsagePage>> {
    return readPortal(this.http.get<UsagePage>('/v1/portal/usage', { params: { from, to, limit: 7 } }),
      { isEmpty: (page) => page.items.length === 0 });
  }
}
