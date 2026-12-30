import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { DeliveryLogComponent } from './delivery-log.component';

const url = '/v1/portal/events';
const messageId = '3c4709f6-4026-46b9-a28c-e4bf84d7274b';
const emptyPage = { items: [], hasMore: false, nextCursor: null };

describe('Portal delivery log', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [DeliveryLogComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
  });
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    const fixture = TestBed.createComponent(DeliveryLogComponent);
    const host: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    const submit = (value: string) => {
      host.querySelector<HTMLInputElement>('input')!.value = value;
      host.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
      fixture.detectChanges();
    };
    return { fixture, host, http, submit };
  }

  it('uses a bounded unfiltered GET and represents a successful empty page', () => {
    const { fixture, host, http } = render();
    expect(host.textContent).toContain('Loading delivery log');
    const first = http.expectOne(`${url}?limit=25`);
    expect(first.request.method).toBe('GET');
    expect(first.request.headers.keys()).toEqual([]);
    first.flush(emptyPage);
    fixture.detectChanges();
    expect(host.textContent).toContain('No delivery events match');
    expect(host.querySelector('table')).toBeNull();
  });

  it('shows allowlisted fields and forwards a cursor only with its original filter', () => {
    const { fixture, host, http, submit } = render();
    http.expectOne(`${url}?limit=25`).flush(emptyPage);
    submit(messageId);
    const request = http.expectOne((current) => current.url === url);
    expect(request.request.params.keys()).toEqual(['limit', 'messageId']);
    expect(request.request.params.get('messageId')).toBe(messageId);
    const event = {
      eventId: 'fixture-event-key', messageId, type: 'remote_accepted',
      occurredAt: '2026-12-29T07:38:00Z', observedAt: '2026-12-29T07:39:00Z',
      providerId: 'external-fixture-provider', recipient: 'recipient@example.invalid',
      subject: 'internal-fixture-subject', payload: { body: 'internal-fixture-content' },
    };
    request.flush({ items: [event], hasMore: true, nextCursor: 'fixture-cursor+/=' });
    fixture.detectChanges();
    expect(host.querySelector('tbody')?.textContent).toContain(messageId);
    expect(host.textContent).toContain('Remote acceptance reported');
    expect([...host.querySelectorAll('time')].map((time) => time.getAttribute('datetime')))
      .toEqual([event.occurredAt, event.observedAt]);
    for (const excluded of [event.eventId, event.providerId, event.recipient, event.subject, event.payload.body]) {
      expect(host.textContent).not.toContain(excluded);
    }

    [...host.querySelectorAll('button')].find((button) => button.textContent?.trim() === 'Next page')!.click();
    const next = http.expectOne((current) => current.url === url);
    expect(next.request.params.get('messageId')).toBe(messageId);
    expect(next.request.params.get('cursor')).toBe('fixture-cursor+/=');
    next.flush(emptyPage);
    submit('');
    http.expectOne(`${url}?limit=25`).flush(emptyPage);
  });

  it('rejects invalid filters and distinguishes grant denial from route unavailability', () => {
    const { fixture, host, http, submit } = render();
    http.expectOne(`${url}?limit=25`).flush(null, { status: 403, statusText: 'Fixture response' });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('does not allow');
    submit('recipient@example.invalid');
    http.expectNone(() => true);
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('valid message ID');

    submit(messageId);
    http.expectOne((current) => current.url === url).flush(null, { status: 404, statusText: 'Fixture response' });
    fixture.detectChanges();
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('unavailable');
    expect(host.textContent).not.toContain('No delivery events match');
  });
});
