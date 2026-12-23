/**
 * Typed TypeScript client for the Mailer HTTP v1 API: `POST /v1/messages` and
 * `GET /v1/messages/{messageId}`.
 *
 * Server-only: this package performs no I/O beyond the injectable/ambient `fetch`, uses no
 * browser APIs, never logs a key, a body or a response, and never holds credentials in a URL.
 *
 * Invariants mirrored from the API and the .NET client (MLR-0089):
 * - every submission carries a single-value `Idempotency-Key`; the caller must reuse the exact
 *   same value when retrying, so a retry after a timeout resolves to the original 202 and message
 *   id instead of creating a second message;
 * - a non-2xx response raises `MailerApiError` carrying the RFC 9457 problem type/status/detail,
 *   never a partial or fabricated result;
 * - a per-request deadline (default 30 s) and caller cancellation abort the request; both are
 *   typed (`kind: "timeout"` / `kind: "aborted"`) so the caller knows the outcome is unknown and
 *   must retry with the same key rather than resend blindly.
 */

import type {
  MessageAccepted,
  MessageRecipientStatus,
  MessageIntakeRequest,
  MessageStatusResponse,
  RecipientStatus,
} from "./contracts.js";

/** Default per-request deadline in milliseconds (matches the .NET client). */
export const DEFAULT_TIMEOUT_MS = 30_000;

/** Why a request failed. Distinguishes an API rejection from an unknown outcome and a caller abort. */
export type MailerApiErrorKind = "api" | "network" | "timeout" | "aborted" | "malformed-response";

/**
 * Structural abort signal. Declared locally so the package stays DOM-free: the tsconfig targets
 * ES2022 without the DOM lib, and the real global (Node or browser) is structurally compatible.
 */
export interface MailerAbortSignal {
  readonly aborted: boolean;
  addEventListener(type: "abort", listener: () => void): void;
  removeEventListener(type: "abort", listener: () => void): void;
}

/** Structural abort controller, same rationale as {@link MailerAbortSignal}. */
export interface MailerAbortController {
  readonly signal: MailerAbortSignal;
  abort(reason?: unknown): void;
}

/** Structural subset of `fetch`'s response this client reads; keeps the package DOM-free. */
export interface MailerFetchResponse {
  readonly ok: boolean;
  readonly status: number;
  readonly headers: { get(name: string): string | null };
  text(): Promise<string>;
}

/** The init shape this client passes to `fetch`; `body` is a pre-serialized JSON string. */
export interface MailerFetchInit {
  readonly method: string;
  readonly headers: Readonly<Record<string, string>>;
  readonly body?: string;
  readonly signal?: MailerAbortSignal;
}

/**
 * The only transport the client needs. Inject a fake or an adapter; the default is the ambient
 * `globalThis.fetch` resolved at call time.
 */
export type MailerFetch = (input: string, init: MailerFetchInit) => Promise<MailerFetchResponse>;

/** Constructor options: transport override and per-client deadline. */
export interface MailerClientOptions {
  /** Transport override (local fakes, adapters, test doubles). Defaults to `globalThis.fetch`. */
  readonly fetch?: MailerFetch;
  /** Per-request deadline in milliseconds; must be a positive integer. Defaults to 30 000. */
  readonly timeoutMs?: number;
}

/** Per-call options: caller cancellation. */
export interface MailerRequestOptions {
  /** Cancels the call; the outcome is unknown, so retry with the same Idempotency-Key. */
  readonly signal?: MailerAbortSignal;
}

/**
 * Raised for a transport failure, a timeout, a caller abort, or a non-success/ malformed response.
 * For `kind: "api"` the HTTP status and RFC 9457 problem fields are populated; for every other
 * kind `statusCode` is null because no usable API outcome exists. The message never contains the
 * API key, the request body or a provider value.
 */
export class MailerApiError extends Error {
  /** The failure discriminator; callers should switch on this rather than on the message text. */
  readonly kind: MailerApiErrorKind;

  /** HTTP status, or null when the request produced no usable API response. */
  readonly statusCode: number | null;

  /** RFC 9457 `type`, when the API returned a problem body. */
  readonly problemType: string | null;

  /** RFC 9457 `detail`, when present. */
  readonly detail: string | null;

  /** RFC 9457 `instance`, when present. */
  readonly instance: string | null;

  /** Retry-After hint in seconds, when the API supplied one (429/retryable 503). */
  readonly retryAfterSeconds: number | null;

  /**
   * @param kind failure discriminator
   * @param message human-readable summary without secrets
   * @param statusCode HTTP status, or null for transport/timeout/abort/malformed outcomes
   * @param problemType RFC 9457 problem type
   * @param detail RFC 9457 detail
   * @param instance RFC 9457 instance URI
   * @param retryAfterSeconds Retry-After hint in seconds, when present
   * @param options original error (for example an abort reason), kept as the cause
   */
  constructor(
    kind: MailerApiErrorKind,
    message: string,
    statusCode: number | null = null,
    problemType: string | null = null,
    detail: string | null = null,
    instance: string | null = null,
    retryAfterSeconds: number | null = null,
    options?: ErrorOptions,
  ) {
    super(message, options);
    this.name = "MailerApiError";
    this.kind = kind;
    this.statusCode = statusCode;
    this.problemType = problemType;
    this.detail = detail;
    this.instance = instance;
    this.retryAfterSeconds = retryAfterSeconds;
  }
}

/** Minimal structural URL constructor; keeps the package free of DOM/Node typings. */
interface UrlCtor {
  new (input: string): { readonly origin: string; readonly protocol: string };
}

/**
 * Validates the base URL and returns it with trailing slashes removed, so a configured path
 * prefix (for example `https://host/mailer`) is preserved. Rejects non-http(s) and unparseable
 * values with a TypeError before any request is made.
 */
function parseBaseUrl(baseUrl: string): string {
  const Url = (globalThis as { URL?: UrlCtor }).URL;
  if (typeof Url !== "function") {
    throw new TypeError("The URL global is unavailable; cannot validate baseUrl.");
  }

  let parsed: { origin: string; protocol: string };
  try {
    parsed = new Url(baseUrl.trim());
  } catch {
    throw new TypeError(`baseUrl is not a valid URL: ${baseUrl}`);
  }

  if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
    throw new TypeError("baseUrl must use the http or https scheme.");
  }

  return baseUrl.trim().replace(/\/+$/, "");
}

/** Minimal structural timer service; the package ships without DOM/Node typings. */
interface TimerService {
  setTimeout(callback: () => void, milliseconds: number): unknown;
  clearTimeout(handle: unknown): void;
}

/** Resolves the ambient timer functions at call time and fails closed when they are absent. */
function getTimerService(): TimerService {
  const global = globalThis as {
    setTimeout?: ((callback: () => void, milliseconds: number) => unknown) | undefined;
    clearTimeout?: ((handle: unknown) => void) | undefined;
  };

  if (typeof global.setTimeout !== "function" || typeof global.clearTimeout !== "function") {
    throw new TypeError("setTimeout/clearTimeout are unavailable; the client cannot enforce its deadline.");
  }

  return { setTimeout: global.setTimeout, clearTimeout: global.clearTimeout };
}

/**
 * Creates the platform abort controller. Resolved through the global so the package does not need
 * DOM typings; throws a typed `TypeError` only when the runtime has neither a global controller
 * nor an injected fetch that does not need cancellation.
 */
function createAbortController(): MailerAbortController {
  const ctor = (globalThis as { AbortController?: new () => MailerAbortController }).AbortController;
  if (typeof ctor !== "function") {
    throw new TypeError(
      "AbortController is unavailable; inject a MailerFetch that performs cancellation itself.",
    );
  }
  return new ctor();
}

/** The ambient fetch, cast once; the structural init keeps the package free of DOM types. */
const defaultFetch: MailerFetch = (input, init) => {
  const fetchGlobal = (globalThis as { fetch?: unknown }).fetch;
  if (typeof fetchGlobal !== "function") {
    return Promise.reject(new TypeError("globalThis.fetch is unavailable; inject a MailerFetch implementation."));
  }
  return (fetchGlobal as MailerFetch)(input, init);
};

/** Reads an integer or HTTP-date Retry-After value as whole seconds; null when absent or unparseable. */
function parseRetryAfterSeconds(value: string | null): number | null {
  if (value === null) {
    return null;
  }

  const trimmed = value.trim();
  if (/^\d+$/.test(trimmed)) {
    return Number(trimmed);
  }

  const deadline = Date.parse(trimmed);
  return Number.isNaN(deadline) ? null : Math.max(0, Math.ceil((deadline - Date.now()) / 1000));
}

/** Requires a non-empty string field of a parsed JSON object. */
function requireStringField(
  body: Record<string, unknown>,
  field: string,
  statusCode: number,
  label: string,
): string {
  const value = body[field];
  if (typeof value !== "string" || value.length === 0) {
    throw new MailerApiError(
      "malformed-response",
      `The Mailer API ${label} is missing a non-empty "${field}" string.`,
      statusCode,
    );
  }
  return value;
}

/** Requires an array of non-empty strings. */
function requireStringArrayField(
  body: Record<string, unknown>,
  field: string,
  statusCode: number,
  label: string,
): string[] {
  const value = body[field];
  if (!Array.isArray(value) || value.some((entry) => typeof entry !== "string" || entry.length === 0)) {
    throw new MailerApiError(
      "malformed-response",
      `The Mailer API ${label} is missing a non-empty "${field}" string array.`,
      statusCode,
    );
  }
  return value as string[];
}

/** Runtime mirror of the contract's recipient status union (contracts.ts is the source of truth). */
const RECIPIENT_STATUSES = [
  "queued",
  "leased",
  "accepted_by_transport",
  "not_accepted_transient",
  "not_accepted_permanent",
  "policy_blocked",
  "unknown",
] as const;

const RECIPIENT_STATUS_SET: ReadonlySet<string> = new Set(RECIPIENT_STATUSES);

/** Narrows a parsed string to the contract's recipient status union. */
function isRecipientStatus(value: unknown): value is MessageRecipientStatus {
  return typeof value === "string" && RECIPIENT_STATUS_SET.has(value);
}

/** Parses a 202 body into the frozen acknowledgment shape. */
function parseAccepted(raw: string, statusCode: number): MessageAccepted {
  let body: Record<string, unknown>;
  try {
    body = JSON.parse(raw) as Record<string, unknown>;
  } catch {
    throw new MailerApiError(
      "malformed-response",
      "The Mailer API returned a 202 body that was not valid JSON.",
      statusCode,
    );
  }

  if (typeof body !== "object" || body === null || Array.isArray(body)) {
    throw new MailerApiError("malformed-response", "The Mailer API 202 body was not a JSON object.", statusCode);
  }

  if (body.status !== "queued") {
    throw new MailerApiError(
      "malformed-response",
      `The Mailer API 202 body declared status "${String(body.status)}" instead of "queued".`,
      statusCode,
    );
  }

  return {
    messageId: requireStringField(body, "messageId", statusCode, "202"),
    status: "queued",
    recipientIds: requireStringArrayField(body, "recipientIds", statusCode, "202"),
    acceptedAt: requireStringField(body, "acceptedAt", statusCode, "202"),
  };
}

/** Parses a 200 body into the frozen scoped status projection. */
function parseStatus(raw: string, statusCode: number): MessageStatusResponse {
  let body: Record<string, unknown>;
  try {
    body = JSON.parse(raw) as Record<string, unknown>;
  } catch {
    throw new MailerApiError(
      "malformed-response",
      "The Mailer API returned a 200 body that was not valid JSON.",
      statusCode,
    );
  }

  if (typeof body !== "object" || body === null || Array.isArray(body)) {
    throw new MailerApiError("malformed-response", "The Mailer API 200 body was not a JSON object.", statusCode);
  }

  const recipientsRaw = body.recipients;
  if (!Array.isArray(recipientsRaw)) {
    throw new MailerApiError(
      "malformed-response",
      "The Mailer API 200 body is missing a \"recipients\" array.",
      statusCode,
    );
  }

  const recipients: RecipientStatus[] = recipientsRaw.map((entry) => {
    if (typeof entry !== "object" || entry === null || Array.isArray(entry)) {
      throw new MailerApiError(
        "malformed-response",
        "The Mailer API 200 body contains a non-object recipient projection.",
        statusCode,
      );
    }
    const projection = entry as Record<string, unknown>;

    // The recipient status union is the compile-time contract; this runtime mirror exists so a
    // payload that invents a status is rejected instead of being widened into a string.
    const rawStatus = projection.status;
    if (!isRecipientStatus(rawStatus)) {
      throw new MailerApiError(
        "malformed-response",
        `The Mailer API 200 recipient has an unexpected "status" value.`,
        statusCode,
      );
    }

    return {
      recipientId: requireStringField(projection, "recipientId", statusCode, "200 recipient"),
      status: rawStatus,
      ...(typeof projection.updatedAt === "string" && projection.updatedAt.length > 0
        ? { updatedAt: projection.updatedAt }
        : {}),
    };
  });

  return {
    messageId: requireStringField(body, "messageId", statusCode, "200"),
    recipients,
  };
}

/**
 * Typed client for the Mailer HTTP v1 API.
 *
 * The client is transport-only: it never contacts a provider, never builds a URL around the API
 * key (which is a header only), and never logs a key, a body or a response. A submission is
 * acknowledged only after the server's durable commit, so any non-202 is an error rather than a
 * queued message. Retry with the same `Idempotency-Key` after a timeout or a 503.
 */
export class MailerClient {
  readonly #baseUrl: string;
  readonly #apiKey: string;
  readonly #timeoutMs: number;
  readonly #fetch: MailerFetch;

  /**
   * @param baseUrl API origin or origin plus path prefix, e.g. `http://localhost:5080`; a trailing
   * slash is ignored and any path prefix is preserved.
   * @param apiKey server-scoped API key, sent as `X-Api-Key`; required and never a query value.
   * @param options transport override and deadline override.
   * @throws TypeError when the base URL is not an absolute http(s) URL, the key is empty, or the
   * deadline is not a positive integer.
   */
  constructor(baseUrl: string, apiKey: string, options: MailerClientOptions = {}) {
    if (typeof baseUrl !== "string" || baseUrl.trim().length === 0) {
      throw new TypeError("A base URL is required.");
    }

    const base = parseBaseUrl(baseUrl);

    if (typeof apiKey !== "string" || apiKey.trim().length === 0) {
      throw new TypeError("A server-scoped API key is required.");
    }

    const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
    if (!Number.isInteger(timeoutMs) || timeoutMs <= 0) {
      throw new TypeError("timeoutMs must be a positive integer.");
    }

    this.#baseUrl = base;
    this.#apiKey = apiKey;
    this.#timeoutMs = timeoutMs;
    this.#fetch = options.fetch ?? defaultFetch;
  }

  /**
   * Submits one message and returns the durable acknowledgment. The message is only acknowledged
   * after the server's commit, so a non-202 is an error, never a queued message.
   *
   * @param request the intake contract payload; the server derives scope from the credential.
   * @param idempotencyKey single-value client key; reuse the exact value when retrying. A changed
   * payload with the same key is rejected with 409.
   * @param requestOptions per-call cancellation.
   * @throws TypeError when the request is malformed or the idempotency key is empty.
   * @throws MailerApiError when the API rejects the submission or the outcome is unknown.
   */
  async submit(
    request: MessageIntakeRequest,
    idempotencyKey: string,
    requestOptions: MailerRequestOptions = {},
  ): Promise<MessageAccepted> {
    assertIntakeRequest(request);
    assertIdempotencyKey(idempotencyKey);

    const response = await this.send(
      "POST",
      "/v1/messages",
      {
        accept: "application/json",
        "X-Api-Key": this.#apiKey,
        "content-type": "application/json",
        "Idempotency-Key": idempotencyKey,
      },
      JSON.stringify(request),
      requestOptions.signal,
    );

    return parseAccepted(await this.readResponse(response), response.status);
  }

  /**
   * Reads the scoped status projection for one message: the message id and one projection per
   * recipient, with no aggregate status, template, expiry or provider value.
   *
   * @param messageId opaque server message id; sent as a single path segment.
   * @param requestOptions per-call cancellation.
   * @throws MailerApiError when the API returns a non-200 or the read fails.
   */
  async getStatus(
    messageId: string,
    requestOptions: MailerRequestOptions = {},
  ): Promise<MessageStatusResponse> {
    assertMessageId(messageId);

    const response = await this.send(
      "GET",
      `/v1/messages/${encodeURIComponent(messageId)}`,
      {
        accept: "application/json",
        "X-Api-Key": this.#apiKey,
      },
      undefined,
      requestOptions.signal,
    );

    return parseStatus(await this.readResponse(response), response.status);
  }

  /**
   * Executes one request under a caller signal and a local deadline. On deadline or abort the
   * underlying fetch is cancelled and a typed error is raised; the caller must retry a submission
   * with the same Idempotency-Key, because the outcome may be unknown.
   */
  private async send(
    method: string,
    path: string,
    headers: Readonly<Record<string, string>>,
    body: string | undefined,
    callerSignal: MailerAbortSignal | undefined,
  ): Promise<MailerFetchResponse> {
    const controller = createAbortController();
    const timers = getTimerService();
    let timedOut = false;
    let callerAborted = false;

    const timer = timers.setTimeout(() => {
      timedOut = true;
      controller.abort();
    }, this.#timeoutMs);

    const onAbort = (): void => {
      callerAborted = true;
      controller.abort();
    };

    if (callerSignal !== undefined) {
      if (callerSignal.aborted) {
        onAbort();
      } else {
        callerSignal.addEventListener("abort", onAbort);
      }
    }

    try {
      return await this.#fetch(`${this.#baseUrl}${path}`, {
        method,
        headers,
        body,
        signal: controller.signal,
      });
    } catch (cause) {
      if (timedOut) {
        throw new MailerApiError(
          "timeout",
          `The Mailer API request timed out after ${this.#timeoutMs} ms; retry with the same Idempotency-Key.`,
          null,
          null,
          null,
          null,
          null,
          { cause },
        );
      }

      if (callerAborted || callerSignal?.aborted === true) {
        throw new MailerApiError(
          "aborted",
          "The Mailer API request was aborted by the caller; retry with the same Idempotency-Key.",
          null,
          null,
          null,
          null,
          null,
          { cause },
        );
      }

      const reason = cause instanceof Error ? cause.message : String(cause);
      throw new MailerApiError(
        "network",
        `The Mailer API request failed before a response: ${reason}`,
        null,
        null,
        null,
        null,
        null,
        { cause },
      );
    } finally {
      timers.clearTimeout(timer);
      callerSignal?.removeEventListener("abort", onAbort);
    }
  }

  /**
   * Reads a response body and converts any non-2xx into a typed `MailerApiError` carrying the
   * RFC 9457 fields (or null problem fields when the body is not JSON). A 2xx with an unusable
   * body is a different failure (`malformed-response`) and is raised by the parsers.
   */
  private async readResponse(response: MailerFetchResponse): Promise<string> {
    const raw = await readText(response);
    if (response.ok) {
      return raw;
    }
    throw toApiError(response, raw);
  }
}

/** Builds the typed error for a non-2xx response, parsing the problem body when it is JSON. */
function toApiError(response: MailerFetchResponse, raw: string): MailerApiError {
  let problem: Record<string, unknown> | null = null;

  if (raw.trim().length > 0) {
    try {
      const parsed: unknown = JSON.parse(raw);
      if (typeof parsed === "object" && parsed !== null && !Array.isArray(parsed)) {
        problem = parsed as Record<string, unknown>;
      }
    } catch {
      problem = null;
    }
  }

  const problemType = optionalStringField(problem, "type");
  const detail = optionalStringField(problem, "detail");
  const instance = optionalStringField(problem, "instance");

  return new MailerApiError(
    "api",
    formatApiMessage(response.status, problemType, detail),
    response.status,
    problemType,
    detail,
    instance,
    parseRetryAfterSeconds(response.headers.get("retry-after")),
  );
}

/** Reads a non-empty optional string field of a parsed problem object. */
function optionalStringField(
  problem: Record<string, unknown> | null,
  field: string,
): string | null {
  const value = problem?.[field];
  return typeof value === "string" && value.length > 0 ? value : null;
}

/** Builds the API error message, mirroring the .NET client and never including secrets. */
function formatApiMessage(statusCode: number, problemType: string | null, detail: string | null): string {
  const type = problemType ?? "unknown problem type";
  return detail === null || detail.length === 0
    ? `Mailer API returned ${statusCode} (${type}).`
    : `Mailer API returned ${statusCode} (${type}): ${detail}`;
}

/** Reads and validates a response body, mapping transport-level body problems to typed errors. */
async function readText(response: MailerFetchResponse): Promise<string> {
  try {
    return await response.text();
  } catch (cause) {
    throw new MailerApiError(
      "malformed-response",
      "The Mailer API response body could not be read.",
      response.status,
      null,
      null,
      null,
      null,
      { cause },
    );
  }
}

/** Requires a non-empty idempotency key; an empty key would silently create a new message. */
function assertIdempotencyKey(idempotencyKey: string): void {
  if (typeof idempotencyKey !== "string" || idempotencyKey.trim().length === 0) {
    throw new TypeError("A non-empty Idempotency-Key is required.");
  }
}

/** Requires a non-empty message id; the path segment is encoded before use. */
function assertMessageId(messageId: string): void {
  if (typeof messageId !== "string" || messageId.trim().length === 0) {
    throw new TypeError("A message id is required.");
  }
}

/** Requires the intake fields the API requires, so a caller error never reaches the server. */
function assertIntakeRequest(request: MessageIntakeRequest): void {
  if (typeof request !== "object" || request === null || Array.isArray(request)) {
    throw new TypeError("request must be an intake object.");
  }

  const { senderIdentityId, recipients, templateId, templateVersion } = request;
  if (typeof senderIdentityId !== "string" || senderIdentityId.trim().length === 0) {
    throw new TypeError("request.senderIdentityId is required.");
  }
  if (typeof templateId !== "string" || templateId.trim().length === 0) {
    throw new TypeError("request.templateId is required.");
  }
  if (!Number.isInteger(templateVersion) || templateVersion < 1) {
    throw new TypeError("request.templateVersion must be a positive integer.");
  }
  if (!Array.isArray(recipients) || recipients.length === 0) {
    throw new TypeError("request.recipients must be a non-empty array.");
  }

  for (const recipient of recipients) {
    if (typeof recipient !== "object" || recipient === null || Array.isArray(recipient)) {
      throw new TypeError("Each request.recipients entry must be an object.");
    }
    if (typeof recipient.address !== "string" || recipient.address.trim().length === 0) {
      throw new TypeError("Each request.recipients entry needs a non-empty address.");
    }
  }
}
