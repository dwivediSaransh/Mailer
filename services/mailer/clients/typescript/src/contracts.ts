/**
 * Mailer HTTP v1 wire contracts.
 *
 * Server-only type surface: this package performs no I/O, uses no browser APIs, and never
 * reads, builds, or emits credential material. It exports types and schema-version literals
 * only.
 *
 * Sources of truth:
 * - services/mailer/contracts/delivery-event.v1.json (normalized delivery event, schema v1)
 * - services/mailer/src/Mailer.Contracts/MessageContracts.cs (intake and aggregate DTOs)
 * - services/mailer/src/Mailer.Api/Endpoints/MessageIntakeEndpoints.cs (POST /v1/messages)
 * - services/mailer/src/Mailer.Api/Endpoints/MessageStatusEndpoints.cs (GET /v1/messages/{id})
 * - services/mailer/src/Mailer.Api/Endpoints/ApiProblem.cs (RFC 9457 problem details)
 *
 * Wire types are camelCase, matching the API's web JSON defaults. Timestamps are RFC 3339
 * strings; the runtime invariants in the .NET contracts (for example observedAt is never
 * earlier than occurredAt, and a submission outcome carries an attemptId) are enforced by the
 * server and are not duplicated as TypeScript conditional types.
 */

/** Wire version of the Mailer HTTP API. */
export const MAILER_API_VERSION = "v1" as const;

/** Schema version of the normalized delivery-event contract. */
export const DELIVERY_EVENT_SCHEMA_VERSION = "1" as const;

export type MailerApiVersion = typeof MAILER_API_VERSION;
export type DeliveryEventSchemaVersion = typeof DELIVERY_EVENT_SCHEMA_VERSION;

/** One recipient address. Addresses are opaque to this package and are never logged. */
export interface MessageRecipient {
  readonly address: string;
}

/**
 * Request body for POST /v1/messages.
 *
 * The server derives tenant/app/stream from the verified credential, never from this body.
 * `variables` is an optional bounded map of template variables; `expiresAt` is optional and the
 * server applies its configured default when omitted; `correlationId` is an optional opaque
 * client reference and never a provider identifier.
 */
export interface MessageIntakeRequest {
  readonly senderIdentityId: string;
  readonly recipients: readonly MessageRecipient[];
  readonly templateId: string;
  readonly templateVersion: number;
  readonly variables?: Readonly<Record<string, string>>;
  readonly expiresAt?: string;
  readonly correlationId?: string;
}

/** Stable 202 Accepted response body. `status` is always "queued". */
export interface MessageAccepted {
  readonly messageId: string;
  readonly status: "queued";
  readonly recipientIds: readonly string[];
  readonly acceptedAt: string;
}

/** Latest per-recipient dispatch outcome. Transport acceptance is not inbox delivery. */
export type MessageRecipientStatus =
  | "queued"
  | "leased"
  | "accepted_by_transport"
  | "not_accepted_transient"
  | "not_accepted_permanent"
  | "policy_blocked"
  | "unknown";

export interface RecipientStatus {
  readonly recipientId: string;
  readonly status: MessageRecipientStatus;
  readonly updatedAt?: string;
}

/** Frozen GET /v1/messages/{id} envelope: one projection per recipient, no provider details. */
export interface MessageStatusResponse {
  readonly messageId: string;
  readonly recipients: readonly RecipientStatus[];
}

/** RFC 9457 problem-details body returned by the API. */
export interface MailerProblemDetails {
  readonly type: string;
  readonly title: string;
  readonly status: number;
  readonly detail: string;
  readonly instance: string;
  readonly errors?: readonly string[];
  readonly timestamp: string;
}

export type DeliveryEventType =
  | "queued"
  | "leased"
  | "accepted_by_transport"
  | "not_accepted_transient"
  | "not_accepted_permanent"
  | "policy_blocked"
  | "unknown"
  | "remote_accepted"
  | "delay"
  | "bounce"
  | "complaint";

export type DeliveryProvenanceClass = "server_observed" | "transport_remote";

export type DeliveryQuarantineReason =
  | "unmatched_correlation"
  | "unknown_source_namespace"
  | "malformed_event"
  | "duplicate_rejection";

type DeliveryEventV1Base = {
  readonly eventId: string;
  readonly schemaVersion: DeliveryEventSchemaVersion;
  readonly tenantId: string;
  readonly messageId: string;
  readonly recipientId: string;
  readonly attemptId: string | null;
  readonly routeVersionId: string;
  readonly occurredAt: string;
  readonly observedAt: string;
  readonly sourceNamespace: string;
  readonly sourceEventId: string;
  readonly rawEventRef: string | null;
};

type DeliverySubmissionEventType =
  | "accepted_by_transport"
  | "not_accepted_transient"
  | "not_accepted_permanent"
  | "policy_blocked"
  | "unknown";

type DeliveryRemoteEventType = "remote_accepted" | "delay" | "bounce" | "complaint";

/**
 * Normalized delivery event (schema v1). `remote_accepted` means the mail server/transport
 * accepted the message for delivery; it is never evidence of inbox delivery. A quarantined
 * event is evidence only and is never applied as an accepted fact.
 */
export type DeliveryEventV1 =
  | (DeliveryEventV1Base & {
      readonly type: "queued" | "leased";
      readonly attemptId: string | null;
      readonly provenanceClass: DeliveryProvenanceClass;
      readonly quarantined: false;
      readonly quarantineReason: null;
    })
  | (DeliveryEventV1Base & {
      readonly type: DeliverySubmissionEventType;
      readonly attemptId: string;
      readonly provenanceClass: DeliveryProvenanceClass;
      readonly quarantined: false;
      readonly quarantineReason: null;
    })
  | (DeliveryEventV1Base & {
      readonly type: DeliveryRemoteEventType;
      readonly attemptId: string | null;
      readonly provenanceClass: "transport_remote";
      readonly quarantined: false;
      readonly quarantineReason: null;
    })
  | (DeliveryEventV1Base & {
      readonly type: "queued" | "leased";
      readonly attemptId: string | null;
      readonly provenanceClass: DeliveryProvenanceClass;
      readonly quarantined: true;
      readonly quarantineReason: DeliveryQuarantineReason;
    })
  | (DeliveryEventV1Base & {
      readonly type: DeliverySubmissionEventType;
      readonly attemptId: string;
      readonly provenanceClass: DeliveryProvenanceClass;
      readonly quarantined: true;
      readonly quarantineReason: DeliveryQuarantineReason;
    })
  | (DeliveryEventV1Base & {
      readonly type: DeliveryRemoteEventType;
      readonly attemptId: string | null;
      readonly provenanceClass: "transport_remote";
      readonly quarantined: true;
      readonly quarantineReason: DeliveryQuarantineReason;
    });