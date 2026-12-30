import { DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { Subject, startWith, switchMap } from 'rxjs';
import { PortalApiService } from './portal-api.service';

function lastSevenCompleteDays(now: Date): { from: string; to: string } {
  const to = Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate());
  return { from: new Date(to - 7 * 86_400_000).toISOString(), to: new Date(to).toISOString() };
}

@Component({
  imports: [DecimalPipe],
  template: `
    <section class="surface" aria-labelledby="usage-heading">
      <h1 id="usage-heading">Usage</h1>
      <p>Last seven complete UTC days</p>
      @let result = usage();
      @switch (result.kind) {
        @case ('loading') { <p role="status">Loading usage…</p> }
        @case ('empty') { <p role="status">No usage is available for this period.</p> }
        @case ('denied') { <p role="alert">Your session does not allow this usage view.</p> }
        @case ('unavailable') {
          <p role="alert">Usage is unavailable.</p>
          <button type="button" class="primary-link" (click)="reload()">Retry</button>
        }
        @case ('ready') {
          @if (!result.value.totalsReconcile) { <p role="status">Usage totals are still reconciling.</p> }
          <div class="usage-table">
            <table aria-label="Daily recipient events">
              <thead><tr><th scope="col">Day (UTC)</th><th scope="col">Accepted</th><th scope="col">Rejected</th><th scope="col">Suppressed</th></tr></thead>
              <tbody>
                @for (row of result.value.items; track row.periodDate) {
                  <tr><th scope="row">{{ row.periodDate }}</th><td>{{ row.totals.acceptedEvents | number }}</td>
                    <td>{{ row.totals.rejectedEvents | number }}</td><td>{{ row.totals.suppressedEvents | number }}</td></tr>
                }
              </tbody>
              <tfoot><tr><th scope="row">Total events</th><td>{{ result.value.totals.acceptedEvents | number }}</td>
                <td>{{ result.value.totals.rejectedEvents | number }}</td><td>{{ result.value.totals.suppressedEvents | number }}</td></tr></tfoot>
            </table>
          </div>
        }
      }
    </section>
  `,
  styles: `
    h1 + p { margin-bottom: 1rem; }
    .usage-table { overflow-x: auto; margin-top: 1rem; }
    table { width: 100%; border-collapse: collapse; }
    th, td { padding: .65rem; text-align: right; white-space: nowrap; border-bottom: 1px solid var(--mailer-line); }
    th:first-child { text-align: left; }
    thead { color: var(--mailer-muted); }
    button { border: 0; cursor: pointer; font: inherit; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class UsageComponent {
  private readonly api = inject(PortalApiService);
  private readonly refresh = new Subject<void>();
  protected readonly usage = toSignal(this.refresh.pipe(startWith(undefined), switchMap(() => {
    const { from, to } = lastSevenCompleteDays(new Date());
    return this.api.readUsage(from, to);
  })), { initialValue: { kind: 'loading' } as const });

  protected reload(): void {
    this.refresh.next();
  }
}
