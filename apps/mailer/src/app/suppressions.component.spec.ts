import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { SuppressionsComponent } from './suppressions.component';

const url = '/v1/portal/suppressions';
const sample = {
  id: 'f42699b1-f3d7-43e5-8db6-78d5c0b9255e', reason: 'Complaint', createdAt: '2026-12-29T07:30:00Z',
  maskedRecipient: 'r***@example.invalid', recipient: 'real-recipient@example.invalid', providerDetail: 'internal-fixture',
};

describe('Portal suppressions', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [SuppressionsComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
  });
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    const fixture = TestBed.createComponent(SuppressionsComponent);
    const host: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    return { fixture, host, http };
  }

  it('shows only masked fields and uses an opaque cursor with the same reason', () => {
    const { fixture, host, http } = render();
    expect(host.textContent).toContain('Loading suppressions');
    http.expectOne(url).flush({ items: [], nextCursor: null, hasMore: false });
    fixture.detectChanges();
    expect(host.textContent).toContain('No suppressions match');

    const filter = host.querySelector('select')!;
    filter.value = 'complaint';
    filter.dispatchEvent(new Event('change'));
    fixture.detectChanges();
    const request = http.expectOne((current) => current.url === url);
    expect(request.request.method).toBe('GET');
    expect(request.request.headers.keys()).toEqual([]);
    expect(request.request.params.keys()).toEqual(['reason']);
    expect(request.request.params.get('reason')).toBe('complaint');
    request.flush({ items: [sample], nextCursor: 'fixture+cursor/=opaque', hasMore: true });
    fixture.detectChanges();
    expect(host.querySelector('tbody')?.textContent).toContain(sample.maskedRecipient);
    expect(host.textContent).toContain('Complaint');
    expect(host.textContent).not.toContain(sample.recipient);
    expect(host.textContent).not.toContain(sample.providerDetail);
    expect([...host.querySelectorAll('button')].map((button) => button.textContent?.trim())).toEqual(['Next page']);
    expect(host.querySelector('input')).toBeNull();

    host.querySelector('button')!.click();
    fixture.detectChanges();
    const next = http.expectOne((current) => current.url === url);
    expect(next.request.params.get('reason')).toBe('complaint');
    expect(next.request.params.get('cursor')).toBe('fixture+cursor/=opaque');
    next.flush({ items: [], nextCursor: null, hasMore: false });
    fixture.detectChanges();
    expect(host.textContent).toContain('First page');

    filter.value = 'invalid_recipient';
    filter.dispatchEvent(new Event('change'));
    const changed = http.expectOne((current) => current.url === url);
    expect(changed.request.params.get('reason')).toBe('invalid_recipient');
    expect(changed.request.params.has('cursor')).toBe(false);
    changed.flush({ items: [], nextCursor: null, hasMore: false });
  });

  it('distinguishes a denied request from an unavailable view with retry', () => {
    const unavailable = render();
    unavailable.http.expectOne(url).flush(null, { status: 503, statusText: 'Fixture response' });
    unavailable.fixture.detectChanges();
    expect(unavailable.host.querySelector('[role="alert"]')?.textContent).toContain('unavailable');
    unavailable.host.querySelector('button')!.click();
    unavailable.http.expectOne(url).flush(null, { status: 403, statusText: 'Fixture response' });
    unavailable.fixture.detectChanges();
    expect(unavailable.host.querySelector('[role="alert"]')?.textContent).toContain('does not allow');
    expect(unavailable.host.textContent).not.toContain('No suppressions match');
    expect(unavailable.host.querySelector('button')).toBeNull();
  });
});
