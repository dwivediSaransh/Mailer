import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { DomainStatusComponent } from './domain-status.component';

const challengeId = '98341794-7e0b-47e1-a9f5-a0967346320f';
const url = `/v1/portal/domains/${challengeId}`;

describe('Domain status', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [DomainStatusComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
  });
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    const fixture = TestBed.createComponent(DomainStatusComponent);
    const host: HTMLElement = fixture.nativeElement;
    const http = TestBed.inject(HttpTestingController);
    fixture.detectChanges();
    const submit = (id: string) => {
      host.querySelector<HTMLInputElement>('input')!.value = id;
      host.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }));
      fixture.detectChanges();
    };
    return { fixture, host, http, submit };
  }

  it('loads an authorized domain and renders only portal-safe fields', () => {
    const { fixture, host, http, submit } = render();
    expect(host.textContent).toContain('Enter the challenge ID');
    submit(challengeId);
    expect(host.textContent).toContain('Loading domain status');
    const request = http.expectOne(url);
    expect(request.request.method).toBe('GET');
    expect(request.request.headers.keys()).toEqual([]);
    request.flush({
      id: challengeId, domain: 'fixture.example.invalid', status: 'verified',
      lastCheckedAt: '2026-12-27T11:00:00Z', verifiedAt: '2026-12-27T11:00:00Z',
      driftDetected: null, routeDisabled: null, verificationToken: 'hidden-fixture-value',
    });
    fixture.detectChanges();
    expect(host.textContent).toContain('fixture.example.invalid');
    expect(host.textContent).toContain('verified');
    expect(host.textContent).toContain('Unknown');
    expect(host.textContent).not.toContain('hidden-fixture-value');
  });

  it('rejects malformed IDs locally and distinguishes absence, denial and failure', () => {
    const { fixture, host, http, submit } = render();
    submit('not-a-domain-id');
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('valid domain challenge ID');
    http.expectNone(() => true);

    for (const [status, expected] of [
      [404, 'No domain matches'], [403, 'does not allow'], [503, 'Domain status is unavailable'],
    ] as const) {
      submit(challengeId);
      http.expectOne(url).flush({ detail: 'internal-fixture-detail' }, { status, statusText: 'Fixture response' });
      fixture.detectChanges();
      expect(host.textContent).toContain(expected);
      expect(host.textContent).not.toContain('internal-fixture-detail');
    }
  });
});
