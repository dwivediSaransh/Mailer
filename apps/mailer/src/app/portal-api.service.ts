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

export type SuppressionFilter = '' | 'complaint' | 'invalid_recipient';

export interface SuppressionPage {
  items: readonly { id: string; reason: 'Complaint' | 'InvalidRecipient'; createdAt: string; maskedRecipient: string }[];
  nextCursor: string | null;
  hasMore: boolean;
}

export interface SupportCase {
  id: string;
  state: 'Open' | 'Investigating' | 'Resolved';
  diagnosis: 'DeliveryPending' | 'DeliveryReported' | 'ConsentOrSuppression' | 'UsageQuestion';
}

export interface DeliveryLogPage {
  items: readonly { eventId: string; messageId: string; type: string; occurredAt: string; observedAt: string }[];
  nextCursor: string | null;
  hasMore: boolean;
}

export interface FeedbackHealthSummary {
  fromInclusive: string;
  toExclusive: string;
  latestObservedAt: string | null;
  remoteAccepted: number;
  delays: number;
  bounces: number;
  complaints: number;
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

  readFeedbackHealth(): Observable<PortalRead<FeedbackHealthSummary>> {
    return readPortal(this.http.get<FeedbackHealthSummary>('/v1/portal/feedback-health'));
  }

  readDomain(id: string): Observable<PortalRead<DomainStatus>> {
    return readPortal(this.http.get<DomainStatus>(`/v1/portal/domains/${encodeURIComponent(id)}`), { missingAsEmpty: true });
  }

  readUsage(from: string, to: string): Observable<PortalRead<UsagePage>> {
    return readPortal(this.http.get<UsagePage>('/v1/portal/usage', { params: { from, to, limit: 7 } }),
      { isEmpty: (page) => page.items.length === 0 });
  }

  readSuppressions(reason: SuppressionFilter, cursor: string | null): Observable<PortalRead<SuppressionPage>> {
    const params: Record<string, string> = {};
    if (reason) params['reason'] = reason;
    if (cursor) params['cursor'] = cursor;
    return readPortal(this.http.get<SuppressionPage>('/v1/portal/suppressions', { params }),
      { isEmpty: (page) => page.items.length === 0 });
  }

  readSupportCase(id: string): Observable<PortalRead<SupportCase>> {
    return readPortal(this.http.get<SupportCase>(`/v1/portal/support/cases/${encodeURIComponent(id)}`),
      { missingAsEmpty: true });
  }

  readDeliveryLog(messageId: string | null, cursor: string | null): Observable<PortalRead<DeliveryLogPage>> {
    const params: Record<string, string> = { limit: '25' };
    if (messageId) params['messageId'] = messageId;
    if (cursor) params['cursor'] = cursor;
    return readPortal(this.http.get<DeliveryLogPage>('/v1/portal/events', { params }),
      { isEmpty: (page) => page.items.length === 0 });
  }
}
