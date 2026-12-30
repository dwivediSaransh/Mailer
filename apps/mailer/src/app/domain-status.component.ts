import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { Subject, of, switchMap } from 'rxjs';
import { DomainStatus, PortalApiService, PortalRead } from './portal-api.service';

@Component({
  imports: [DatePipe],
  template: `
    <section class="surface" aria-labelledby="domain-heading">
      <h1 id="domain-heading">Domains</h1>
      <form (submit)="lookUp($event, challengeId.value)">
        <label for="challenge-id">Domain challenge ID</label>
        <div class="lookup">
          <input #challengeId id="challenge-id" name="challengeId" required maxlength="36" autocomplete="off"
            spellcheck="false" [attr.aria-invalid]="invalidId() ? 'true' : null" />
          <button type="submit" class="primary-link">Look up domain</button>
        </div>
      </form>
      @let result = domain();
      @if (invalidId()) {
        <p role="alert">Enter a valid domain challenge ID.</p>
      } @else {
        @switch (result.kind) {
          @case ('idle') { <p>Enter the challenge ID from domain onboarding to check verification.</p> }
          @case ('loading') { <p role="status">Loading domain status…</p> }
          @case ('empty') { <p role="status">No domain matches that challenge ID.</p> }
          @case ('denied') { <p role="alert">Your session does not allow this domain lookup.</p> }
          @case ('unavailable') { <p role="alert">Domain status is unavailable. Try the lookup again.</p> }
          @case ('ready') {
            <dl aria-label="Domain verification">
              <dt>Domain</dt><dd>{{ result.value.domain }}</dd>
              <dt>Verification</dt><dd>{{ result.value.status }}</dd>
              <dt>Last check (UTC)</dt><dd>{{ (result.value.lastCheckedAt | date:'medium':'UTC') ?? 'Pending' }}</dd>
              <dt>Verified at (UTC)</dt><dd>{{ (result.value.verifiedAt | date:'medium':'UTC') ?? 'Pending' }}</dd>
              <dt>DNS drift</dt><dd>{{ result.value.driftDetected === null ? 'Unknown' : result.value.driftDetected ? 'Detected' : 'Clear' }}</dd>
              <dt>Sending route</dt><dd>{{ result.value.routeDisabled === null ? 'Unknown' : result.value.routeDisabled ? 'Disabled' : 'Enabled' }}</dd>
            </dl>
          }
        }
      }
    </section>
  `,
  styles: `
    form { margin: 1.25rem 0; }
    label { display: block; font-weight: 650; }
    .lookup { display: flex; flex-wrap: wrap; gap: .6rem; margin-top: .4rem; }
    input { min-width: 12rem; width: min(100%, 25rem); max-width: 100%; padding: .6rem; border: 1px solid var(--mailer-line); border-radius: .4rem; font: inherit; }
    button { margin: 0; border: 0; cursor: pointer; font: inherit; }
    dl { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 2fr); gap: .6rem; }
    dt { color: var(--mailer-muted); }
    dd { margin: 0; overflow-wrap: anywhere; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DomainStatusComponent {
  private readonly api = inject(PortalApiService);
  private readonly ids = new Subject<string | null>();
  protected readonly invalidId = signal(false);
  protected readonly domain = toSignal(this.ids.pipe(switchMap((id) => id === null
    ? of<PortalRead<DomainStatus>>({ kind: 'idle' })
    : this.api.readDomain(id))), { initialValue: { kind: 'idle' } as const });

  protected lookUp(event: Event, value: string): void {
    event.preventDefault();
    const id = value.trim();
    const valid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id);
    this.invalidId.set(!valid);
    this.ids.next(valid ? id : null);
  }
}
