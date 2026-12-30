import { DatePipe } from '@angular/common';
import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { Subject, startWith, switchMap } from 'rxjs';
import { PortalApiService } from './portal-api.service';

const eventLabels = new Map<string, string>([
  ['queued', 'Queued'], ['leased', 'Leased'], ['accepted_by_transport', 'Accepted by transport'],
  ['not_accepted_transient', 'Temporary rejection'], ['not_accepted_permanent', 'Permanent rejection'],
  ['policy_blocked', 'Blocked by policy'], ['unknown', 'Unknown outcome'],
  ['remote_accepted', 'Remote acceptance reported'], ['delay', 'Delay reported'],
  ['bounce', 'Bounce reported'], ['complaint', 'Complaint reported'],
]);

@Component({
  imports: [DatePipe],
  template: `
    <section class="surface" aria-labelledby="delivery-heading">
      <h1 id="delivery-heading">Delivery log</h1>
      <form (submit)="filterByMessage($event, message.value)">
        <label for="delivery-message-id">Message ID (optional)</label>
        <div class="lookup">
          <input #message id="delivery-message-id" name="messageId" maxlength="36" autocomplete="off"
            spellcheck="false" [attr.aria-invalid]="invalidId() ? 'true' : null" />
          <button type="submit" class="primary-link">Filter log</button>
        </div>
      </form>
      @let result = log();
      @if (invalidId()) {
        <p role="alert">Enter a valid message ID or leave the field empty.</p>
      } @else {
        @switch (result.kind) {
          @case ('loading') { <p role="status">Loading delivery log…</p> }
          @case ('empty') { <p role="status">No delivery events match this view.</p> }
          @case ('denied') { <p role="alert">Your session does not allow this delivery log.</p> }
          @case ('unavailable') {
            <p role="alert">The delivery log is unavailable.</p>
            <button type="button" class="primary-link" (click)="load(pageCursor())">Retry</button>
          }
          @case ('ready') {
            <div class="delivery-table">
              <table aria-label="Delivery events">
                <thead>
                  <tr><th scope="col">Message ID</th><th scope="col">Event</th><th scope="col">Occurred (UTC)</th><th scope="col">Observed (UTC)</th></tr>
                </thead>
                <tbody>
                  @for (row of result.value.items; track row.eventId) {
                    <tr>
                      <th scope="row"><code>{{ row.messageId }}</code></th>
                      <td>{{ labels.get(row.type) ?? 'Unknown event' }}</td>
                      <td><time [attr.datetime]="row.occurredAt">{{ row.occurredAt | date:'medium':'UTC' }}</time></td>
                      <td><time [attr.datetime]="row.observedAt">{{ row.observedAt | date:'medium':'UTC' }}</time></td>
                    </tr>
                  }
                </tbody>
              </table>
            </div>
            @if (result.value.hasMore && result.value.nextCursor; as nextCursor) {
              <button type="button" class="primary-link" (click)="load(nextCursor)">Next page</button>
            }
          }
        }
        @if (pageCursor() && result.kind !== 'loading' && result.kind !== 'denied') {
          <button type="button" class="primary-link first-page" (click)="load(null)">First page</button>
        }
      }
    </section>
  `,
  styles: `
    form { margin: 1.25rem 0; }
    label { display: block; font-weight: 650; }
    .lookup { display: flex; flex-wrap: wrap; gap: .6rem; margin-top: .4rem; }
    input { width: min(100%, 25rem); padding: .6rem; border: 1px solid var(--mailer-line); border-radius: .4rem; font: inherit; }
    button { border: 0; cursor: pointer; font: inherit; }
    form button { margin: 0; }
    .delivery-table { overflow-x: auto; }
    table { width: 100%; border-collapse: collapse; }
    th, td { padding: .65rem; text-align: left; border-bottom: 1px solid var(--mailer-line); }
    th { overflow-wrap: anywhere; }
    thead { color: var(--mailer-muted); }
    .first-page { margin-inline-start: .5rem; }
  `,
  changeDetection: ChangeDetectionStrategy.OnPush,
})
export class DeliveryLogComponent {
  private readonly api = inject(PortalApiService);
  private readonly requests = new Subject<{ messageId: string | null; cursor: string | null }>();
  private messageId: string | null = null;
  protected readonly invalidId = signal(false);
  protected readonly pageCursor = signal<string | null>(null);
  protected readonly labels = eventLabels;
  protected readonly log = toSignal(this.requests.pipe(
    startWith({ messageId: null, cursor: null }),
    switchMap(({ messageId, cursor }) => this.api.readDeliveryLog(messageId, cursor)),
  ), { initialValue: { kind: 'loading' } as const });

  protected filterByMessage(event: Event, value: string): void {
    event.preventDefault();
    const id = value.trim();
    const invalid = !!id && (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(id)
      || id === '00000000-0000-0000-0000-000000000000');
    this.invalidId.set(invalid);
    if (invalid) return;
    this.messageId = id || null;
    this.load(null);
  }

  protected load(cursor: string | null): void {
    this.pageCursor.set(cursor);
    this.requests.next({ messageId: this.messageId, cursor });
  }
}
