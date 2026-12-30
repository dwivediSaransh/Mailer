import { ChangeDetectionStrategy, Component } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { portalSections } from './app.routes';

@Component({
  selector: 'mailer-root',
  imports: [RouterLink, RouterLinkActive, RouterOutlet],
  template: `
    <a class="skip-link" href="#main-content">Skip to content</a>
    <div class="portal-layout">
      <header class="portal-rail">
        <a class="wordmark" routerLink="/">Mailer</a>
        <nav aria-label="Portal">
          @for (section of sections; track section.path) {
            <a
              [routerLink]="'/' + section.path"
              routerLinkActive="is-current"
              [routerLinkActiveOptions]="{ exact: true }"
              ariaCurrentWhenActive="page"
            >{{ section.label }}</a>
          }
        </nav>
      </header>
      <main id="main-content" tabindex="-1">
        <router-outlet />
      </main>
    </div>
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class AppComponent {
  protected readonly sections = portalSections;
}
