import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { UsageComponent } from './usage.component';

const url = '/v1/portal/usage';
const totals = { acceptedEvents: 7, rejectedEvents: 2, suppressedEvents: 1, totalEvents: 10, distinctRecipients: 5 };

describe('Portal usage', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [UsageComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
  });
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    const fixture = TestBed.createComponent(UsageComponent);
    fixture.detectChanges();
    const host: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    return { fixture, host, http };
  }

  it('requests seven complete UTC days and shows authorized recipient event totals', () => {
    const { fixture, host, http } = render();
    expect(host.textContent).toContain('Loading usage');
    const request = http.expectOne((current) => current.url === url);
    const from = request.request.params.get('from')!;
    const to = request.request.params.get('to')!;
    expect(request.request.headers.keys()).toEqual([]);
    expect(request.request.params.get('limit')).toBe('7');
    expect(from).toMatch(/T00:00:00\.000Z$/);
    expect(to).toMatch(/T00:00:00\.000Z$/);
    expect(Date.parse(to) - Date.parse(from)).toBe(7 * 86_400_000);
    expect(to.slice(0, 10)).toBe(new Date().toISOString().slice(0, 10));

    request.flush({ totals, totalsReconcile: false, items: [{ periodDate: from.slice(0, 10), totals }] });
    fixture.detectChanges();
    expect(host.querySelector('tbody')?.textContent).toContain(from.slice(0, 10));
    expect(host.querySelector('tfoot')?.textContent).toContain('Total events');
    expect(host.querySelector('tbody td')?.textContent).toBe('7');
    expect(host.textContent).toContain('still reconciling');
  });

  it('represents empty data separately from a denied request', () => {
    const first = render();
    first.http.expectOne((request) => request.url === url).flush({ totals, totalsReconcile: true, items: [] });
    first.fixture.detectChanges();
    expect(first.host.textContent).toContain('No usage is available');
    expect(first.host.querySelector('table')).toBeNull();

    const second = render();
    second.http.expectOne((request) => request.url === url).flush(null, { status: 401, statusText: 'Fixture response' });
    second.fixture.detectChanges();
    expect(second.host.querySelector('[role="alert"]')?.textContent).toContain('does not allow');
  });

  it.each([404, 503])('supports a successful retry after usage returns HTTP %s', (status) => {
    const { fixture, host, http } = render();
    http.expectOne((request) => request.url === url).flush(null, { status, statusText: 'Fixture response' });
    fixture.detectChanges();
    expect(host.textContent).toContain('Usage is unavailable');
    host.querySelector('button')!.click();
    fixture.detectChanges();
    expect(host.textContent).toContain('Loading usage');
    http.expectOne((request) => request.url === url).flush({ totals, totalsReconcile: true, items: [] });
    fixture.detectChanges();
    expect(host.textContent).toContain('No usage is available');
  });
});
