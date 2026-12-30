import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { ActivatedRoute, RouterLink, Routes } from '@angular/router';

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
  { path: '', label: 'Overview' },
  { path: 'domains', label: 'Domains' },
  { path: 'events', label: 'Delivery log' },
  { path: 'usage', label: 'Usage' },
  { path: 'suppressions', label: 'Suppressions' },
  { path: 'support', label: 'Support' },
] as const;

export const routes: Routes = [
  ...portalSections.map(({ path, label }) => ({
    path,
    title: `${label} | Mailer`,
    data: { heading: label },
    component: PortalSectionComponent,
  })),
  { path: '**', redirectTo: '' },
];
