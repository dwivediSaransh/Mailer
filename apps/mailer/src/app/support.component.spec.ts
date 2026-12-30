import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { SupportComponent } from './support.component';

const caseId = '9a6b4b8d-21b7-4959-8bb9-bef856781f57';
const url = `/v1/portal/support/cases/${caseId}`;

describe('Portal support', () => {
  beforeEach(() => {
    TestBed.configureTestingModule({
      imports: [SupportComponent],
      providers: [provideHttpClient(), provideHttpClientTesting()],
    });
  });
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  function render() {
    const fixture = TestBed.createComponent(SupportComponent);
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

  it('uses the audited GET for a case and renders only the coarse result', () => {
    const { fixture, host, http, submit } = render();
    expect(host.textContent).toContain('Enter a case ID');
    submit(caseId);
    expect(host.textContent).toContain('Loading support case');
    const request = http.expectOne(url);
    expect(request.request.method).toBe('GET');
    expect(request.request.headers.keys()).toEqual([]);
    expect(request.request.params.keys()).toEqual([]);
    request.flush({ id: caseId, state: 'Investigating', diagnosis: 'ConsentOrSuppression',
      recipient: 'private@example.invalid', notes: 'internal-fixture-notes' });
    fixture.detectChanges();
    expect(host.textContent).toContain('Investigating');
    expect(host.textContent).toContain('Consent or suppression');
    expect(host.textContent).not.toContain('private@example.invalid');
    expect(host.textContent).not.toContain('internal-fixture-notes');
    expect([...host.querySelectorAll('button')].map((button) => button.textContent?.trim())).toEqual(['Look up case']);
  });

  it('preserves assignment confidentiality and separates invalid, denied, and unavailable cases', () => {
    const { fixture, host, http, submit } = render();
    submit('../cases/outside-scope');
    expect(host.querySelector('[role="alert"]')?.textContent).toContain('valid support case ID');
    http.expectNone(() => true);
    for (const [status, text] of [
      [404, 'No assigned case matches'], [403, 'does not allow'], [503, 'Support status is unavailable'],
    ] as const) {
      submit(caseId);
      http.expectOne(url).flush({ detail: 'internal-fixture-detail' }, { status, statusText: 'Fixture response' });
      fixture.detectChanges();
      expect(host.textContent).toContain(text);
      expect(host.textContent).not.toContain('internal-fixture-detail');
    }
  });
});
