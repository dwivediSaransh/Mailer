/**
 * Focused tests for the typed TypeScript client (MLR-0094) against a local fake transport.
 *
 * No live endpoint, no provider, no network: every request is served by an injected `MailerFetch`
 * fake that records the URL, headers and body and returns a canned response. The suite covers the
 * frozen v1 contract, idempotency-key reuse on retry after a timeout, typed API errors (including
 * the mandatory Retry-After on 429), the scoped status projection, caller cancellation, and the
 * adverse conditions (malformed bodies, invalid local input) that must not reach the server.
 */

import assert from "node:assert/strict";
import test from "node:test";

import { MailerApiError, MailerClient } from "../src/client.ts";
import type { MailerFetch, MailerFetchInit, MailerFetchResponse } from "../src/client.ts";
import type { MessageIntakeRequest } from "../src/contracts.ts";

const API_KEY = "test_key_not_a_secret";
const BASE_URL = "https://mailer.test";
const MESSAGE_ID = "11111111-1111-1111-1111-111111111111";
const RECIPIENT_ID = "22222222-2222-2222-2222-222222222222";

interface RecordedCall {
  readonly url: string;
  readonly init: MailerFetchInit;
}

interface MockTransport {
  readonly fetch: MailerFetch;
  readonly calls: RecordedCall[];
}

/** Builds a fake transport that records every call and answers with the given handler. */
function mockTransport(
  handler: (call: RecordedCall, callIndex: number) => MailerFetchResponse | Promise<MailerFetchResponse>,
): MockTransport {
  const calls: RecordedCall[] = [];
  const fetch: MailerFetch = async (input, init) => {
    const call: RecordedCall = { url: input, init };
    calls.push(call);
    return handler(call, calls.length - 1);
  };
  return { fetch, calls };
}

/** Builds a response with a JSON (or raw string) body and lowercase header names. */
function jsonResponse(
  status: number,
  body: unknown,
  headers: Record<string, string> = {},
): MailerFetchResponse {
  const raw = typeof body === "string" ? body : JSON.stringify(body);
  const normalized: Record<string, string> = {};
  for (const [name, value] of Object.entries(headers)) {
    normalized[name.toLowerCase()] = value;
  }
  return {
    ok: status >= 200 && status < 300,
    status,
    headers: { get: (name) => normalized[name.toLowerCase()] ?? null },
    text: async () => raw,
  };
}

/** Reads a header case-insensitively from a recorded call. */
function header(call: RecordedCall, name: string): string | undefined {
  const wanted = name.toLowerCase();
  for (const [key, value] of Object.entries(call.init.headers)) {
    if (key.toLowerCase() === wanted) {
      return value;
    }
  }
  return undefined;
}

function intakeRequest(): MessageIntakeRequest {
  return {
    senderIdentityId: MESSAGE_ID,
    recipients: [{ address: "ada@invalid.test" }],
    templateId: "welcome",
    templateVersion: 1,
    variables: { name: "Ada" },
    correlationId: "corr-0094",
  };
}

const acceptedBody = {
  messageId: MESSAGE_ID,
  status: "queued",
  recipientIds: [RECIPIENT_ID],
  acceptedAt: "2026-12-23T10:00:00Z",
};

const statusBody = {
  messageId: MESSAGE_ID,
  recipients: [
    { recipientId: RECIPIENT_ID, status: "queued", updatedAt: "2026-12-23T10:00:00Z" },
  ],
};

function problemBody(status: number, type: string, detail: string): Record<string, unknown> {
  return { type, title: "Problem", status, detail, instance: "/v1/messages", timestamp: "2026-12-23T10:00:00Z" };
}

test("submit posts the frozen v1 intake payload with the API key and idempotency key", async () => {
  const transport = mockTransport(() => jsonResponse(202, acceptedBody));
  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

  const request = intakeRequest();
  const accepted = await client.submit(request, "idem-0094");

  assert.equal(accepted.messageId, MESSAGE_ID);
  assert.equal(accepted.status, "queued");
  assert.deepEqual(accepted.recipientIds, [RECIPIENT_ID]);
  assert.equal(accepted.acceptedAt, "2026-12-23T10:00:00Z");

  assert.equal(transport.calls.length, 1);
  const call = transport.calls[0]!;
  assert.equal(call.url, `${BASE_URL}/v1/messages`);
  assert.equal(call.init.method, "POST");
  assert.equal(header(call, "x-api-key"), API_KEY);
  assert.equal(header(call, "idempotency-key"), "idem-0094");
  assert.match(header(call, "content-type") ?? "", /^application\/json/);

  // The body is the contract payload verbatim (camelCase, no provider identifiers) and the key
  // travels only in the header, never in the URL or the body.
  assert.deepEqual(JSON.parse(call.init.body ?? "null"), request);
  assert.ok(!call.url.includes(API_KEY));
  assert.equal(call.url.includes("?"), false);
  assert.ok(!JSON.stringify(request).toLowerCase().includes("provider"));
});

test("retrying after a timeout reuses the same idempotency key and returns the original message id", async () => {
  const transport = mockTransport((_call, index) => {
    if (index === 0) {
      // Hang until the client's deadline aborts the signal, then surface an abort like the runtime.
      return new Promise<MailerFetchResponse>((_resolve, reject) => {
        const signal = _call.init.signal;
        assert.ok(signal, "the client must pass a signal so the deadline can cancel the request");
        if (signal.aborted) {
          reject(new DOMException("aborted", "AbortError"));
          return;
        }
        signal.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
      });
    }
    return jsonResponse(202, acceptedBody);
  });

  const client = new MailerClient(BASE_URL, API_KEY, {
    fetch: transport.fetch,
    timeoutMs: 25,
  });

  await assert.rejects(
    client.submit(intakeRequest(), "idem-stable"),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "timeout" &&
      error.statusCode === null &&
      /same Idempotency-Key/.test(error.message),
  );

  const replay = await client.submit(intakeRequest(), "idem-stable");

  assert.equal(replay.messageId, MESSAGE_ID);
  assert.equal(replay.status, "queued");
  assert.deepEqual(
    transport.calls.map((call) => header(call, "idempotency-key")),
    ["idem-stable", "idem-stable"],
  );
  assert.deepEqual(
    transport.calls.map((call) => call.init.method),
    ["POST", "POST"],
  );
});

test("maps non-2xx problem bodies to typed MailerApiError values, including Retry-After", async () => {
  const cases = [
    { status: 401, type: "urn:mailer:problem:unauthenticated", detail: "A valid scoped credential is required.", retryAfter: null },
    { status: 403, type: "urn:mailer:problem:forbidden-sender", detail: "The sender identity is outside the credential grant.", retryAfter: null },
    { status: 404, type: "urn:mailer:problem:not-found", detail: "The message does not exist or is not visible to this credential.", retryAfter: null },
    { status: 409, type: "urn:mailer:problem:idempotency-conflict", detail: "The idempotency key is bound to different content.", retryAfter: null },
    { status: 413, type: "urn:mailer:problem:payload-too-large", detail: "The request body exceeds the configured intake limit.", retryAfter: null },
    { status: 429, type: "urn:mailer:problem:rate-limited", detail: "The scoped quota is exhausted.", retryAfter: 5 },
    { status: 503, type: "urn:mailer:problem:precommit-unavailable", detail: "The intake did not complete; the request was not acknowledged.", retryAfter: 5 },
  ] as const;

  for (const expected of cases) {
    const transport = mockTransport(() =>
      jsonResponse(expected.status, problemBody(expected.status, expected.type, expected.detail), {
        "Retry-After": expected.retryAfter === null ? undefined : String(expected.retryAfter),
      }),
    );
    const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

    await assert.rejects(
      client.submit(intakeRequest(), `idem-${expected.status}`),
      (error: unknown) => {
        assert.ok(error instanceof MailerApiError, `expected MailerApiError for ${expected.status}`);
        assert.equal(error.kind, "api");
        assert.equal(error.statusCode, expected.status);
        assert.equal(error.problemType, expected.type);
        assert.equal(error.detail, expected.detail);
        assert.equal(error.retryAfterSeconds, expected.retryAfter);
        assert.equal(error.instance, "/v1/messages");
        assert.match(error.message, new RegExp(String(expected.status)));
        // The key and the payload must never leak into the error surface.
        assert.ok(!error.message.includes(API_KEY));
        assert.ok(!error.message.includes("ada@invalid.test"));
        return true;
      },
    );
  }
});

test("getStatus returns the scoped projection and sends no idempotency key", async () => {
  const transport = mockTransport(() => jsonResponse(200, statusBody));
  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

  const status = await client.getStatus(MESSAGE_ID);

  assert.equal(status.messageId, MESSAGE_ID);
  assert.equal(status.recipients.length, 1);
  assert.deepEqual(status.recipients[0], {
    recipientId: RECIPIENT_ID,
    status: "queued",
    updatedAt: "2026-12-23T10:00:00Z",
  });

  const call = transport.calls[0]!;
  assert.equal(call.url, `${BASE_URL}/v1/messages/${MESSAGE_ID}`);
  assert.equal(call.init.method, "GET");
  assert.equal(header(call, "x-api-key"), API_KEY);
  assert.equal(header(call, "idempotency-key"), undefined);
  assert.equal(header(call, "content-type"), undefined);
});

test("cancelling an in-flight request raises a typed aborted error and cancels the transport", async () => {
  const controller = new AbortController();
  let signalSeen: AbortSignal | undefined;

  const transport = mockTransport(
    (_call) =>
      new Promise<MailerFetchResponse>((_resolve, reject) => {
        const signal = _call.init.signal;
        assert.ok(signal, "the client must pass a signal so caller cancellation can be observed");
        signalSeen = signal;
        if (signal.aborted) {
          reject(new DOMException("aborted", "AbortError"));
          return;
        }
        signal.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
      }),
  );

  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch, timeoutMs: 5_000 });

  const pending = client.submit(intakeRequest(), "idem-abort", { signal: controller.signal });
  setTimeout(() => controller.abort(), 5);

  await assert.rejects(
    pending,
    (error: unknown) =>
      error instanceof MailerApiError && error.kind === "aborted" && error.statusCode === null,
  );

  assert.ok(signalSeen !== undefined);
  assert.equal(signalSeen.aborted, true, "the transport must receive the cancelled signal");
});

test("a success body that violates the contract is rejected as malformed, not coerced", async () => {
  const wrongStatus = mockTransport(() => jsonResponse(202, { ...acceptedBody, status: "sent" }));
  const wrongStatusClient = new MailerClient(BASE_URL, API_KEY, { fetch: wrongStatus.fetch });
  await assert.rejects(
    wrongStatusClient.submit(intakeRequest(), "idem-bad-status"),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "malformed-response" &&
      error.statusCode === 202,
  );

  const notJson = mockTransport(() => jsonResponse(500, "<html>boom</html>"));
  const notJsonClient = new MailerClient(BASE_URL, API_KEY, { fetch: notJson.fetch });
  await assert.rejects(
    notJsonClient.submit(intakeRequest(), "idem-bad-json"),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "api" &&
      error.statusCode === 500 &&
      error.problemType === null &&
      error.detail === null,
  );
});

test("invalid local input fails before any network call", async () => {
  const transport = mockTransport(() => jsonResponse(202, acceptedBody));
  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

  assert.throws(() => new MailerClient("", API_KEY, { fetch: transport.fetch }), TypeError);
  assert.throws(() => new MailerClient("ftp://mailer.test", API_KEY, { fetch: transport.fetch }), TypeError);
  assert.throws(() => new MailerClient(BASE_URL, "   ", { fetch: transport.fetch }), TypeError);
  assert.throws(
    () => new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch, timeoutMs: 0 }),
    TypeError,
  );

  await assert.rejects(
    client.submit(intakeRequest(), "   "),
    (error: unknown) => error instanceof TypeError && !(error instanceof MailerApiError),
  );

  // The rejected submission never touched the transport.
  assert.equal(transport.calls.length, 0);
});

test("migration contract supports multi-recipient intake, expiresAt, and documented recipient statuses without provider leakage", async () => {
  const transport = mockTransport((call) => {
    if (call.init.method === "POST") {
      return jsonResponse(202, {
        messageId: MESSAGE_ID,
        status: "queued",
        recipientIds: [RECIPIENT_ID, "33333333-3333-3333-3333-333333333333"],
        acceptedAt: "2026-12-31T12:00:00Z",
      });
    }
    return jsonResponse(200, {
      messageId: MESSAGE_ID,
      recipients: [
        { recipientId: RECIPIENT_ID, status: "accepted_by_transport", updatedAt: "2026-12-31T12:01:00Z" },
        { recipientId: "33333333-3333-3333-3333-333333333333", status: "policy_blocked", updatedAt: "2026-12-31T12:01:05Z" },
      ],
    });
  });

  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });
  const request: MessageIntakeRequest = {
    senderIdentityId: MESSAGE_ID,
    recipients: [{ address: "ada@invalid.test" }, { address: "grace@invalid.test" }],
    templateId: "order-confirmation",
    templateVersion: 3,
    variables: { orderNumber: "ORD-10042" },
    expiresAt: "2026-12-31T23:59:59Z",
    correlationId: "outbox-evt-0217",
  };

  const accepted = await client.submit(request, "outbox-evt-0217");
  assert.equal(accepted.messageId, MESSAGE_ID);
  assert.equal(accepted.recipientIds.length, 2);

  const sentBody = JSON.parse(transport.calls[0]!.init.body ?? "{}") as Record<string, unknown>;
  for (const forbidden of [
    "tenantId",
    "appId",
    "streamId",
    "provider",
    "providerMessageId",
    "routeId",
    "from",
    "html",
    "text",
    "attachments",
    "cc",
    "bcc",
  ]) {
    assert.equal(forbidden in sentBody, false, `unexpected migration field ${forbidden}`);
  }

  const status = await client.getStatus(MESSAGE_ID);
  assert.deepEqual(
    status.recipients.map((r) => r.status),
    ["accepted_by_transport", "policy_blocked"],
  );
});

test("migration error contract rejects 400/422 without retrying and allows safe 503 replay with the same key", async () => {
  for (const nonRetryable of [
    { status: 400, type: "urn:mailer:problem:invalid-request", detail: "Invalid recipient syntax." },
    { status: 422, type: "urn:mailer:problem:template-invalid", detail: "The template version is not published." },
  ]) {
    const transport = mockTransport(() =>
      jsonResponse(nonRetryable.status, problemBody(nonRetryable.status, nonRetryable.type, nonRetryable.detail)),
    );
    const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

    await assert.rejects(
      client.submit(intakeRequest(), `idem-${nonRetryable.status}`),
      (error: unknown) =>
        error instanceof MailerApiError &&
        error.kind === "api" &&
        error.statusCode === nonRetryable.status &&
        error.problemType === nonRetryable.type &&
        !error.message.includes(API_KEY) &&
        !error.message.includes("ada@invalid.test"),
    );
    assert.equal(transport.calls.length, 1);
  }

  let attempts = 0;
  const retryTransport = mockTransport(() => {
    attempts += 1;
    if (attempts === 1) {
      return jsonResponse(
        503,
        problemBody(503, "urn:mailer:problem:precommit-unavailable", "The intake did not complete."),
        { "Retry-After": "2" },
      );
    }
    return jsonResponse(202, acceptedBody);
  });

  const retryClient = new MailerClient(BASE_URL, API_KEY, { fetch: retryTransport.fetch });
  await assert.rejects(
    retryClient.submit(intakeRequest(), "idem-503-ts"),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "api" &&
      error.statusCode === 503 &&
      error.retryAfterSeconds === 2,
  );

  const replay = await retryClient.submit(intakeRequest(), "idem-503-ts");
  assert.equal(replay.messageId, MESSAGE_ID);
  assert.deepEqual(
    retryTransport.calls.map((c) => header(c, "idempotency-key")),
    ["idem-503-ts", "idem-503-ts"],
  );
});

test("network failure surfaces MailerApiError kind network without leaking credentials or body", async () => {
  const transport = mockTransport(() => Promise.reject(new Error("ECONNREFUSED 127.0.0.1:5080")));
  const client = new MailerClient(BASE_URL, API_KEY, { fetch: transport.fetch });

  await assert.rejects(
    client.submit(intakeRequest(), "idem-network"),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "network" &&
      error.statusCode === null &&
      !error.message.includes(API_KEY) &&
      !error.message.includes("ada@invalid.test"),
  );
});