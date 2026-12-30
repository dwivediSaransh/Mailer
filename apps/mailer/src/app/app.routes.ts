import { DatePipe, DecimalPipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { RouterLink, Routes } from '@angular/router';
import { DeliveryLogComponent } from './delivery-log.component';
import { DomainStatusComponent } from './domain-status.component';
import { PortalApiService } from './portal-api.service';
import { SupportComponent } from './support.component';
import { SuppressionsComponent } from './suppressions.component';
import { UsageComponent } from './usage.component';

@Component({
  imports: [DatePipe, DecimalPipe, RouterLink],
  template: `
    <section class="surface" aria-labelledby="section-title">
      <h1 id="section-title">Overview</h1>
      <a class="primary-link" routerLink="/domains">View domain status</a>
      <section class="feedback" aria-labelledby="feedback-title">
        <h2 id="feedback-title">Delivery feedback</h2>
        @let result = feedback();
        @switch (result.kind) {
          @case ('loading') { <p role="status">Loading delivery feedback…</p> }
          @case ('denied') { <p role="alert">Your session does not allow this delivery feedback view.</p> }
          @case ('unavailable') { <p role="alert">Delivery feedback is unavailable.</p> }
          @case ('ready') {
            <p>
              <time [attr.datetime]="result.value.fromInclusive">
                {{ result.value.fromInclusive | date:'yyyy-MM-dd HH:mm:ss':'UTC' }}
              </time>
              to
              <time [attr.datetime]="result.value.toExclusive">
                {{ result.value.toExclusive | date:'yyyy-MM-dd HH:mm:ss':'UTC' }}
              </time>
              UTC
            </p>
            @if (result.value.latestObservedAt; as latest) {
              <p>
                Latest report observed
                <time [attr.datetime]="latest">{{ latest | date:'yyyy-MM-dd HH:mm:ss':'UTC' }}</time>
                UTC
              </p>
              <dl>
                <div><dt>Remote acceptance reports</dt><dd>{{ result.value.remoteAccepted | number }}</dd></div>
                <div><dt>Delay reports</dt><dd>{{ result.value.delays | number }}</dd></div>
                <div><dt>Bounce reports</dt><dd>{{ result.value.bounces | number }}</dd></div>
                <div><dt>Complaint reports</dt><dd>{{ result.value.complaints | number }}</dd></div>
              </dl>
            } @else {
              <p role="status">No remote feedback was observed in this window.</p>
            }
          }
        }
      </section>
    </section>
  `,
  styles: `
    .feedback { margin-top: 1.5rem; }
    .feedback h2 { margin: 0 0 .5rem; }
    .feedback dl { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 10rem), 1fr)); gap: .75rem; }
    .feedback dl div { border-top: 1px solid var(--mailer-line); padding-top: .5rem; }
    .feedback dd { margin: 0; font-size: 1.25rem; font-weight: 600; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
class OverviewComponent {
  protected readonly feedback = toSignal(inject(PortalApiService).readFeedbackHealth(), { requireSync: true });
}

export const portalSections = [
  { path: '', label: 'Overview', component: OverviewComponent },
  { path: 'domains', label: 'Domains', component: DomainStatusComponent },
  { path: 'events', label: 'Delivery log', component: DeliveryLogComponent },
  { path: 'usage', label: 'Usage', component: UsageComponent },
  { path: 'suppressions', label: 'Suppressions', component: SuppressionsComponent },
  { path: 'support', label: 'Support', component: SupportComponent },
] as const;

export const routes: Routes = [
  ...portalSections.map(({ path, label, component }) => ({
    path,
    title: `${label} | Mailer`,
    data: { heading: label },
    component,
  })),
  { path: '**', redirectTo: '' },
];
