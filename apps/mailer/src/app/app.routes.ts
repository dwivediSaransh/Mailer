import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { ActivatedRoute, RouterLink, Routes } from '@angular/router';
import { DeliveryLogComponent } from './delivery-log.component';
import { DomainStatusComponent } from './domain-status.component';
import { SupportComponent } from './support.component';
import { SuppressionsComponent } from './suppressions.component';
import { UsageComponent } from './usage.component';

@Component({
  imports: [RouterLink],
  template: `
    <section class="surface" aria-labelledby="section-title">
      <h1 id="section-title">{{ heading }}</h1>
      @if (heading === 'Overview') {
        <p>Choose a section to view your project's mail settings and activity.</p>
        <a class="primary-link" routerLink="/domains">View domain status</a>
      } @else {
        <p>This section is awaiting connection to the portal.</p>
      }
    </section>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
class PortalSectionComponent {
  readonly heading: string = inject(ActivatedRoute).snapshot.data['heading'];
}

export const portalSections = [
  { path: '', label: 'Overview', component: PortalSectionComponent },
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
