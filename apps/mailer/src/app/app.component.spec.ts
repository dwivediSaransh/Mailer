import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { AppComponent } from './app.component';
import { routes } from './app.routes';

describe('Mailer portal shell', () => {
  it('renders the overview and reaches every visible section', async () => {
    TestBed.configureTestingModule({
      imports: [AppComponent],
      providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
    });
    const fixture = TestBed.createComponent(AppComponent);
    const router = TestBed.inject(Router);
    const portal: HTMLElement = fixture.nativeElement;
    fixture.detectChanges();

    for (const [path, heading] of [
      ['/', 'Overview'], ['/domains', 'Domains'], ['/events', 'Delivery log'], ['/usage', 'Usage'],
      ['/suppressions', 'Suppressions'], ['/support', 'Support'],
    ] as const) {
      await router.navigateByUrl(path);
      fixture.detectChanges();
      await fixture.whenStable();
      expect(portal.querySelector('main h1')?.textContent?.trim()).toBe(heading);
      expect(portal.querySelector('nav [aria-current="page"]')?.textContent?.trim()).toBe(heading);
    }

    expect(portal.querySelector('.skip-link')?.getAttribute('href')).toBe('#main-content');
  });
});
