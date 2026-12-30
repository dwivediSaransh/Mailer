import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { describe, expect, it } from 'vitest';
import { AppComponent } from './app.component';
import { routes } from './app.routes';

const feedbackPath = '/v1/portal/feedback-health';
const emptyFeedback = {
  fromInclusive: '2026-12-28T12:00:00Z',
  toExclusive: '2026-12-29T12:00:00Z',
  latestObservedAt: null,
  remoteAccepted: 0, delays: 0, bounces: 0, complaints: 0,
};

function mountPortal() {
  TestBed.configureTestingModule({
    imports: [AppComponent],
    providers: [provideRouter(routes), provideHttpClient(), provideHttpClientTesting()],
  });
  const fixture = TestBed.createComponent(AppComponent);
  const portal: HTMLElement = fixture.nativeElement;
  fixture.detectChanges();
  return { fixture, portal, router: TestBed.inject(Router), http: TestBed.inject(HttpTestingController) };
}

describe('Mailer portal shell', () => {
  it('renders the overview and reaches every visible section', async () => {
    const { fixture, portal, router, http } = mountPortal();

    for (const [path, heading] of [
      ['/', 'Overview'], ['/domains', 'Domains'], ['/events', 'Delivery log'], ['/usage', 'Usage'],
      ['/suppressions', 'Suppressions'], ['/support', 'Support'],
    ] as const) {
      await router.navigateByUrl(path);
      fixture.detectChanges();
      if (path === '/') http.expectOne(feedbackPath).flush(emptyFeedback);
      await fixture.whenStable();
      expect(portal.querySelector('main h1')?.textContent?.trim()).toBe(heading);
      expect(portal.querySelector('nav [aria-current="page"]')?.textContent?.trim()).toBe(heading);
    }

    expect(portal.querySelector('.skip-link')?.getAttribute('href')).toBe('#main-content');
  });

  it('shows only the selected stream feedback counts and UTC observation times', async () => {
    const { fixture, portal, router, http } = mountPortal();
    await router.navigateByUrl('/');
    fixture.detectChanges();
    expect(portal.querySelector('[role="status"]')?.textContent).toContain('Loading delivery feedback');
    const request = http.expectOne({ method: 'GET', url: feedbackPath });
    expect(request.request.params.keys()).toEqual([]);
    request.flush({
      ...emptyFeedback, latestObservedAt: '2026-12-29T11:00:00Z',
      remoteAccepted: 9, delays: 4, bounces: 2, complaints: 1,
      provider: 'hidden-provider', recipient: 'hidden-recipient',
    });
    fixture.detectChanges();
    expect(Array.from(portal.querySelectorAll('dd'), (node) => node.textContent?.trim())).toEqual(['9', '4', '2', '1']);
    expect(Array.from(portal.querySelectorAll('time'), (node) => node.textContent?.trim())).toEqual([
      '2026-12-28 12:00:00', '2026-12-29 12:00:00', '2026-12-29 11:00:00',
    ]);
    expect(portal.querySelector('[aria-labelledby="feedback-title"]')?.textContent).toContain('UTC');
    expect(portal.textContent).not.toContain('hidden-');
    expect(portal.querySelector('a.primary-link')?.getAttribute('href')).toBe('/domains');
    http.verify();
  });

  it('shows the observation window when there are no reports', async () => {
    const { fixture, portal, router, http } = mountPortal();
    await router.navigateByUrl('/');
    fixture.detectChanges();
    http.expectOne(feedbackPath).flush(emptyFeedback);
    fixture.detectChanges();
    expect(portal.querySelector('[role="status"]')?.textContent).toContain('No remote feedback was observed');
    expect(portal.querySelectorAll('time')).toHaveLength(2);
    expect(portal.querySelector('dl')).toBeNull();
    http.verify();
  });

  it.each([
    [401, 'Your session does not allow this delivery feedback view.'],
    [403, 'Your session does not allow this delivery feedback view.'],
    [503, 'Delivery feedback is unavailable.'],
  ])('distinguishes an HTTP %i failure from an empty observation window', async (status, message) => {
    const { fixture, portal, router, http } = mountPortal();
    await router.navigateByUrl('/');
    fixture.detectChanges();
    http.expectOne(feedbackPath).flush(null, { status, statusText: message });
    fixture.detectChanges();
    expect(portal.querySelector('[role="alert"]')?.textContent).toContain(message);
    expect(portal.querySelector('dl')).toBeNull();
    http.verify();
  });
});
