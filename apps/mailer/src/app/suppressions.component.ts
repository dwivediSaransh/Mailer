import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { Subject, startWith, switchMap } from 'rxjs';
import { PortalApiService, SuppressionFilter } from './portal-api.service';

@Component({
  imports: [DatePipe],
  template: `
    <section class="surface" aria-labelledby="suppression-heading">
      <h1 id="suppression-heading">Suppressions</h1>
      <div class="filter">
        <label for="suppression-reason">Reason</label>
        <select #reason id="suppression-reason" (change)="filterBy(reason.value)">
          <option value="">All reasons</option>
          <option value="complaint">Complaint</option>
          <option value="invalid_recipient">Invalid recipient</option>
        </select>
      </div>
      @let result = suppressions();
      @switch (result.kind) {
        @case ('loading') { <p role="status">Loading suppressions…</p> }
        @case ('empty') { <p role="status">No suppressions match this filter.</p> }
        @case ('denied') { <p role="alert">Your session does not allow this suppression view.</p> }
        @case ('unavailable') {
          <p role="alert">Suppressions are unavailable.</p>
          <button type="button" class="primary-link" (click)="load(pageCursor())">Retry</button>
        }
        @case ('ready') {
          <div class="suppression-table">
            <table aria-label="Suppressed recipients">
              <thead><tr><th scope="col">Masked recipient</th><th scope="col">Reason</th><th scope="col">Created (UTC)</th></tr></thead>
              <tbody>
                @for (row of result.value.items; track row.id) {
                  <tr>
                    <th scope="row">{{ row.maskedRecipient }}</th>
                    <td>{{ reasonLabels[row.reason] ?? 'Unknown' }}</td>
                    <td><time [attr.datetime]="row.createdAt">{{ row.createdAt | date:'medium':'UTC' }}</time></td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
          @if (result.value.hasMore && result.value.nextCursor; as nextCursor) {
            <button type="button" class="primary-link" (click)="load(nextCursor)">Next page</button>
          }
        }
      }
      @if (pageCursor() && result.kind !== 'loading' && result.kind !== 'denied') {
        <button type="button" class="primary-link first-page" (click)="load(null)">First page</button>
      }
    </section>
  `,
  styles: `
    .filter { display: flex; flex-wrap: wrap; align-items: center; gap: .6rem; margin: 1.25rem 0; }
    label { font-weight: 650; }
    select { padding: .4rem; border: 1px solid var(--mailer-line); border-radius: .4rem; font: inherit; }
    .suppression-table { overflow-x: auto; }
    table { width: 100%; border-collapse: collapse; }
    th, td { padding: .65rem; text-align: left; border-bottom: 1px solid var(--mailer-line); }
    thead { color: var(--mailer-muted); }
    button { border: 0; cursor: pointer; font: inherit; }
    .first-page { margin-inline-start: .5rem; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class SuppressionsComponent {
  private readonly api = inject(PortalApiService);
  private readonly requests = new Subject<{ reason: SuppressionFilter; cursor: string | null }>();
  private reason: SuppressionFilter = '';
  protected readonly pageCursor = signal<string | null>(null);
  protected readonly reasonLabels = { Complaint: 'Complaint', InvalidRecipient: 'Invalid recipient' };
  protected readonly suppressions = toSignal(this.requests.pipe(
    startWith({ reason: '' as const, cursor: null }),
    switchMap(({ reason, cursor }) => this.api.readSuppressions(reason, cursor)),
  ), { initialValue: { kind: 'loading' } as const });

  protected filterBy(value: string): void {
    this.reason = value === 'complaint' || value === 'invalid_recipient' ? value : '';
    this.load(null);
  }

  protected load(cursor: string | null): void {
    this.pageCursor.set(cursor);
    this.requests.next({ reason: this.reason, cursor });
  }
}
