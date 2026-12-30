import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { Subject, of, switchMap } from 'rxjs';
import { PortalApiService, PortalRead, SupportCase } from './portal-api.service';

@Component({
  template: `
    <section class="surface" aria-labelledby="support-heading">
      <h1 id="support-heading">Support</h1>
      <form (submit)="lookUp($event, caseId.value)">
        <label for="support-case-id">Assigned case ID</label>
        <div class="lookup">
          <input #caseId id="support-case-id" name="caseId" required maxlength="36" autocomplete="off"
            spellcheck="false" [attr.aria-invalid]="invalidId() ? 'true' : null" />
          <button type="submit" class="primary-link">Look up case</button>
        </div>
      </form>
      @let result = supportCase();
      @if (invalidId()) {
        <p role="alert">Enter a valid support case ID.</p>
      } @else {
        @switch (result.kind) {
          @case ('idle') { <p>Enter a case ID to review an assigned case.</p> }
          @case ('loading') { <p role="status">Loading support case…</p> }
          @case ('empty') { <p role="status">No assigned case matches that ID.</p> }
          @case ('denied') { <p role="alert">Your session does not allow this support lookup.</p> }
          @case ('unavailable') { <p role="alert">Support status is unavailable. Try the lookup again.</p> }
          @case ('ready') {
            <dl aria-label="Assigned support case">
              <dt>Case ID</dt><dd>{{ result.value.id }}</dd>
              <dt>Status</dt><dd>{{ stateLabels[result.value.state] ?? 'Unknown' }}</dd>
              <dt>Diagnosis</dt><dd>{{ diagnosisLabels[result.value.diagnosis] ?? 'Unknown' }}</dd>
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
export class SupportComponent {
  private readonly api = inject(PortalApiService);
  private readonly ids = new Subject<string | null>();
  protected readonly invalidId = signal(false);
  protected readonly stateLabels = { Open: 'Open', Investigating: 'Investigating', Resolved: 'Resolved' };
  protected readonly diagnosisLabels = {
    DeliveryPending: 'Delivery pending', DeliveryReported: 'Delivery reported',
    ConsentOrSuppression: 'Consent or suppression', UsageQuestion: 'Usage question',
  };
  protected readonly supportCase = toSignal(this.ids.pipe(switchMap((id) => id === null
    ? of<PortalRead<SupportCase>>({ kind: 'idle' })
    : this.api.readSupportCase(id))), { initialValue: { kind: 'idle' } as const });

  protected lookUp(event: Event, value: string): void {
    event.preventDefault();
    const id = value.trim();
    const valid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id);
    this.invalidId.set(!valid);
    this.ids.next(valid ? id : null);
  }
}
