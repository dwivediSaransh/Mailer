/**
 * Server-side source-outbox dispatcher sample using the typed Mailer TypeScript client (MLR-0154 / MLR-0257).
 *
 * Mirrors `services/mailer/samples/dotnet/SourceOutboxSample.cs`:
 * - Credentials (`baseUrl`, `apiKey`) and transport (`fetch`) are server-injected via options.
 * - Idempotency keys are deterministically derived from immutable source-event identity
 *   (`sourceSystem`, `eventType`, `eventId`) using length-prefixed SHA-256 (`outbox-v1-<hex>`).
 * - Template variables are snapshotted at dispatch entry so retries send the exact same payload.
 * - Retries occur only on ambiguous outcomes (`timeout`, `network`, or HTTP 502/503/504) and
 *   always reuse the exact same `Idempotency-Key`. Definitive rejections (such as 401 or 409)
 *   and caller cancellations (`aborted`) fail immediately without retrying.
 */

import { createHash } from "node:crypto";

import { MailerApiError, MailerClient } from "../src/client.ts";
import type { MailerAbortSignal, MailerFetch } from "../src/client.ts";
import type { MessageAccepted, MessageIntakeRequest } from "../src/contracts.ts";

/**
 * Immutable source-system outbox event. The tuple (`sourceSystem`, `eventType`, `eventId`)
 * uniquely identifies the event across retries.
 */
export interface SourceOutboxEvent {
  readonly sourceSystem: string;
  readonly eventType: string;
  readonly eventId: string;
  readonly senderIdentityId: string;
  readonly recipientAddress: string;
  readonly templateId: string;
  readonly templateVersion: number;
  readonly variables?: Readonly<Record<string, string>>;
  readonly correlationId?: string;
}

/** Server-injected options for {@link SourceOutboxDispatcher}. */
export interface SourceOutboxOptions {
  readonly baseUrl: string;
  readonly apiKey: string;
  readonly fetch?: MailerFetch;
  readonly timeoutMs?: number;
}

/** Per-dispatch options. */
export interface OutboxDispatchOptions {
  readonly maxAttempts?: number;
  readonly signal?: MailerAbortSignal;
}

/** Result of dispatching one {@link SourceOutboxEvent} through {@link SourceOutboxDispatcher}. */
export interface OutboxDispatchResult {
  readonly accepted: MessageAccepted;
  readonly idempotencyKey: string;
  readonly attempts: number;
}

function assertNonBlank(value: string, label: string): string {
  if (typeof value !== "string" || value.trim().length === 0) {
    throw new TypeError(`${label} is required.`);
  }
  return value;
}

/**
 * Derives a stable, collision-resistant idempotency key from immutable source-event identity.
 * Length-prefixed encoding prevents boundary collisions across segments.
 */
export function deriveIdempotencyKey(sourceEvent: SourceOutboxEvent): string {
  if (typeof sourceEvent !== "object" || sourceEvent === null) {
    throw new TypeError("sourceEvent is required.");
  }

  const sourceSystem = assertNonBlank(sourceEvent.sourceSystem, "sourceSystem");
  const eventType = assertNonBlank(sourceEvent.eventType, "eventType");
  const eventId = assertNonBlank(sourceEvent.eventId, "eventId");

  const canonical =
    `${sourceSystem.length}:${sourceSystem}|` +
    `${eventType.length}:${eventType}|` +
    `${eventId.length}:${eventId}`;
  const hash = createHash("sha256").update(canonical, "utf8").digest("hex");
  return `outbox-v1-${hash}`;
}

function isAmbiguousOutcome(error: unknown): boolean {
  if (!(error instanceof MailerApiError)) {
    return false;
  }

  if (error.kind === "timeout" || error.kind === "network") {
    return true;
  }

  return (
    error.kind === "api" &&
    (error.statusCode === 502 || error.statusCode === 503 || error.statusCode === 504)
  );
}

/**
 * Server-side outbox dispatcher sample using the typed {@link MailerClient}.
 */
export class SourceOutboxDispatcher {
  readonly #client: MailerClient;

  constructor(options: SourceOutboxOptions) {
    if (typeof options !== "object" || options === null) {
      throw new TypeError("options is required.");
    }

    const baseUrl = assertNonBlank(options.baseUrl, "baseUrl");
    const apiKey = assertNonBlank(options.apiKey, "apiKey");

    this.#client = new MailerClient(baseUrl, apiKey, {
      fetch: options.fetch,
      timeoutMs: options.timeoutMs,
    });
  }

  /**
   * Submits `sourceEvent` using a single stable `Idempotency-Key`.
   * Retries only when the outcome is ambiguous (client timeout, network failure before a
   * response, or HTTP 502/503/504); definitive rejections and caller cancellations fail immediately.
   */
  async dispatch(
    sourceEvent: SourceOutboxEvent,
    options: OutboxDispatchOptions = {},
  ): Promise<OutboxDispatchResult> {
    if (typeof sourceEvent !== "object" || sourceEvent === null) {
      throw new TypeError("sourceEvent is required.");
    }

    const maxAttempts = options.maxAttempts ?? 3;
    if (!Number.isInteger(maxAttempts) || maxAttempts < 1) {
      throw new RangeError("maxAttempts must be a positive integer.");
    }

    const idempotencyKey = deriveIdempotencyKey(sourceEvent);
    const variablesSnapshot: Readonly<Record<string, string>> = sourceEvent.variables
      ? Object.freeze({ ...sourceEvent.variables })
      : Object.freeze({});
    const intake: MessageIntakeRequest = {
      senderIdentityId: sourceEvent.senderIdentityId,
      recipients: [{ address: sourceEvent.recipientAddress }],
      templateId: sourceEvent.templateId,
      templateVersion: sourceEvent.templateVersion,
      variables: variablesSnapshot,
      ...(sourceEvent.correlationId !== undefined
        ? { correlationId: sourceEvent.correlationId }
        : {}),
    };

    for (let attempt = 1; attempt <= maxAttempts; attempt++) {
      try {
        const accepted = await this.#client.submit(intake, idempotencyKey, {
          signal: options.signal,
        });
        return { accepted, idempotencyKey, attempts: attempt };
      } catch (error: unknown) {
        if (attempt < maxAttempts && isAmbiguousOutcome(error)) {
          // Outcome is unknown (timeout, transport failure, or 502/503/504); retry with the
          // exact same Idempotency-Key so the server replays instead of duplicating.
          continue;
        }
        throw error;
      }
    }

    throw new Error("Unreachable retry loop termination.");
  }
}
