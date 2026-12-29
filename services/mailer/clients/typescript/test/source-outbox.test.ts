/**
 * Focused tests for the TypeScript source-outbox sample (MLR-0257) against a local fake transport.
 *
 * Uses injected synthetic transport (`MailerFetch`) and synthetic credentials; no live endpoint,
 * network, browser credentials, or package/config changes.
 */

import assert from "node:assert/strict";
import { createServer } from "node:http";
import type { AddressInfo } from "node:net";
import test from "node:test";

import { MailerApiError } from "../src/client.ts";
import type { MailerFetch, MailerFetchInit, MailerFetchResponse } from "../src/client.ts";
import { deriveIdempotencyKey, SourceOutboxDispatcher } from "../samples/source-outbox.ts";
import type { SourceOutboxEvent } from "../samples/source-outbox.ts";

const SERVER_INJECTED_KEY = "server_injected_test_key";
const BASE_URL = "https://mailer.test";
const MESSAGE_ID = "33333333-3333-3333-3333-333333333333";
const RECIPIENT_ID = "44444444-4444-4444-4444-444444444444";

interface RecordedCall {
  readonly url: string;
  readonly init: MailerFetchInit;
}

interface MockTransport {
  readonly fetch: MailerFetch;
  readonly calls: RecordedCall[];
}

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

function header(call: RecordedCall, name: string): string | undefined {
  const wanted = name.toLowerCase();
  for (const [key, value] of Object.entries(call.init.headers)) {
    if (key.toLowerCase() === wanted) {
      return value;
    }
  }
  return undefined;
}

function sampleEvent(overrides: Partial<SourceOutboxEvent> = {}): SourceOutboxEvent {
  return {
    sourceSystem: "billing",
    eventType: "invoice.issued",
    eventId: "evt-001",
    senderIdentityId: MESSAGE_ID,
    recipientAddress: "outbox@invalid.test",
    templateId: "invoice-notice",
    templateVersion: 1,
    variables: { invoice: "INV-100" },
    correlationId: "corr-001",
    ...overrides,
  };
}

const acceptedBody = {
  messageId: MESSAGE_ID,
  status: "queued",
  recipientIds: [RECIPIENT_ID],
  acceptedAt: "2026-12-27T12:00:00Z",
};

function problemBody(status: number, type: string, detail: string): Record<string, unknown> {
  return {
    type,
    title: "Problem",
    status,
    detail,
    instance: "/v1/messages",
    timestamp: "2026-12-27T12:00:00Z",
  };
}

test("two retries after ambiguous outcomes (timeout then 503) reuse the exact same idempotency key", async () => {
  const transport = mockTransport((call, index) => {
    if (index === 0) {
      return new Promise<MailerFetchResponse>((_resolve, reject) => {
        const signal = call.init.signal;
        if (!signal) {
          assert.fail("client must pass an abort signal for deadline enforcement");
        }
        if (signal.aborted) {
          reject(new DOMException("aborted", "AbortError"));
          return;
        }
        signal.addEventListener("abort", () => reject(new DOMException("aborted", "AbortError")));
      });
    }

    if (index === 1) {
      return jsonResponse(
        503,
        problemBody(503, "urn:mailer:problem:unavailable", "Temporary outage."),
      );
    }

    return jsonResponse(202, acceptedBody);
  });

  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: BASE_URL,
    apiKey: SERVER_INJECTED_KEY,
    fetch: transport.fetch,
    timeoutMs: 25,
  });

  const event = sampleEvent();
  const result = await dispatcher.dispatch(event, { maxAttempts: 3 });

  assert.equal(result.attempts, 3);
  assert.equal(result.accepted.messageId, MESSAGE_ID);
  assert.equal(result.accepted.status, "queued");
  assert.equal(result.idempotencyKey, deriveIdempotencyKey(event));
  assert.match(result.idempotencyKey, /^outbox-v1-[0-9a-f]{64}$/);

  assert.equal(transport.calls.length, 3);
  for (const call of transport.calls) {
    assert.equal(call.url, `${BASE_URL}/v1/messages`);
    assert.equal(call.init.method, "POST");
    assert.equal(header(call, "x-api-key"), SERVER_INJECTED_KEY);
    assert.equal(header(call, "idempotency-key"), result.idempotencyKey);
  }
});

test("distinct source events derive distinct idempotency keys and resist boundary collisions", async () => {
  const transport = mockTransport(() => jsonResponse(202, acceptedBody));
  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: BASE_URL,
    apiKey: SERVER_INJECTED_KEY,
    fetch: transport.fetch,
  });

  const first = await dispatcher.dispatch(sampleEvent({ eventId: "evt-A" }));
  const second = await dispatcher.dispatch(sampleEvent({ eventId: "evt-B" }));

  const boundaryA = deriveIdempotencyKey(
    sampleEvent({ sourceSystem: "app|a", eventType: "evt", eventId: "1" }),
  );
  const boundaryB = deriveIdempotencyKey(
    sampleEvent({ sourceSystem: "app", eventType: "a|evt", eventId: "1" }),
  );

  assert.notEqual(first.idempotencyKey, second.idempotencyKey);
  assert.notEqual(boundaryA, boundaryB);
  assert.equal(transport.calls.length, 2);
  assert.notEqual(
    header(transport.calls[0]!, "idempotency-key"),
    header(transport.calls[1]!, "idempotency-key"),
  );
});

test("definitive conflict (409) fails immediately without retrying or leaking credentials", async () => {
  const transport = mockTransport(() =>
    jsonResponse(
      409,
      problemBody(409, "urn:mailer:problem:idempotency-conflict", "Payload mismatch."),
    ),
  );

  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: BASE_URL,
    apiKey: SERVER_INJECTED_KEY,
    fetch: transport.fetch,
  });

  await assert.rejects(
    dispatcher.dispatch(sampleEvent({ eventId: "evt-409" }), { maxAttempts: 3 }),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "api" &&
      error.statusCode === 409 &&
      !error.message.includes(SERVER_INJECTED_KEY),
  );

  assert.equal(transport.calls.length, 1);
});

test("caller cancellation fails immediately as aborted without retrying", async () => {
  const controller = new AbortController();
  controller.abort();

  const transport = mockTransport((call) => {
    if (call.init.signal?.aborted) {
      return Promise.reject(new DOMException("aborted", "AbortError"));
    }
    return jsonResponse(202, acceptedBody);
  });
  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: BASE_URL,
    apiKey: SERVER_INJECTED_KEY,
    fetch: transport.fetch,
  });

  await assert.rejects(
    dispatcher.dispatch(sampleEvent({ eventId: "evt-abort" }), {
      maxAttempts: 3,
      signal: controller.signal,
    }),
    (error: unknown) => error instanceof MailerApiError && error.kind === "aborted",
  );

  assert.equal(transport.calls.length, 1);
});

test("blank server credentials or invalid source-event identity fail before any transport call", async () => {
  assert.throws(
    () => new SourceOutboxDispatcher({ baseUrl: BASE_URL, apiKey: " " }),
    TypeError,
  );
  assert.throws(
    () => new SourceOutboxDispatcher({ baseUrl: " ", apiKey: SERVER_INJECTED_KEY }),
    TypeError,
  );

  const transport = mockTransport(() => jsonResponse(202, acceptedBody));
  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: BASE_URL,
    apiKey: SERVER_INJECTED_KEY,
    fetch: transport.fetch,
  });

  await assert.rejects(
    dispatcher.dispatch(sampleEvent({ eventId: "  " })),
    TypeError,
  );
  await assert.rejects(
    dispatcher.dispatch(sampleEvent(), { maxAttempts: 0 }),
    RangeError,
  );
  assert.equal(transport.calls.length, 0);
});

test("MLR-0154 mock HTTP server retry preserves Idempotency-Key, server X-Api-Key, and snapshotted variables", async (t) => {
  const received: Array<{
    method: string | undefined;
    url: string | undefined;
    apiKey: string | string[] | undefined;
    idempotencyKey: string | string[] | undefined;
    body: Record<string, unknown>;
  }> = [];

  const mutableVariables: Record<string, string> = { invoice: "INV-2026-01" };

  const server = createServer((req, res) => {
    const chunks: Buffer[] = [];
    req.on("data", (chunk: Buffer) => chunks.push(chunk));
    req.on("end", () => {
      const parsed = JSON.parse(Buffer.concat(chunks).toString("utf8")) as Record<string, unknown>;
      received.push({
        method: req.method,
        url: req.url,
        apiKey: req.headers["x-api-key"],
        idempotencyKey: req.headers["idempotency-key"],
        body: parsed,
      });

      if (received.length === 1) {
        // Mutate caller's variables object after the first attempt to prove dispatch-entry snapshotting.
        mutableVariables.invoice = "INV-MUTATED-AFTER-DISPATCH";
        res.writeHead(503, { "content-type": "application/problem+json" });
        res.end(
          JSON.stringify(
            problemBody(503, "urn:mailer:problem:unavailable", "Transient upstream error."),
          ),
        );
        return;
      }

      res.writeHead(202, { "content-type": "application/json" });
      res.end(JSON.stringify(acceptedBody));
    });
  });

  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
  t.after(() => new Promise<void>((resolve, reject) => server.close((err) => (err ? reject(err) : resolve()))));

  const { port } = server.address() as AddressInfo;
  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: `http://127.0.0.1:${port}`,
    apiKey: SERVER_INJECTED_KEY,
    timeoutMs: 2_000,
  });

  const event = sampleEvent({ eventId: "evt-http-503", variables: mutableVariables });
  const result = await dispatcher.dispatch(event, { maxAttempts: 3 });

  assert.equal(result.attempts, 2);
  assert.equal(result.accepted.messageId, MESSAGE_ID);
  assert.equal(result.idempotencyKey, deriveIdempotencyKey(event));
  assert.equal(received.length, 2);

  for (const req of received) {
    assert.equal(req.method, "POST");
    assert.equal(req.url, "/v1/messages");
    assert.equal(req.apiKey, SERVER_INJECTED_KEY);
    assert.equal(req.idempotencyKey, result.idempotencyKey);
    assert.deepEqual(req.body.variables, { invoice: "INV-2026-01" });
  }
});

test("MLR-0154 mock HTTP server 409 conflict fails immediately without retry or credential leak", async (t) => {
  let requests = 0;
  const server = createServer((_req, res) => {
    requests += 1;
    res.writeHead(409, { "content-type": "application/problem+json" });
    res.end(
      JSON.stringify(
        problemBody(409, "urn:mailer:problem:idempotency-conflict", "Conflicting payload."),
      ),
    );
  });

  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", () => resolve()));
  t.after(() => new Promise<void>((resolve, reject) => server.close((err) => (err ? reject(err) : resolve()))));

  const { port } = server.address() as AddressInfo;
  const dispatcher = new SourceOutboxDispatcher({
    baseUrl: `http://127.0.0.1:${port}`,
    apiKey: SERVER_INJECTED_KEY,
    timeoutMs: 2_000,
  });

  await assert.rejects(
    dispatcher.dispatch(sampleEvent({ eventId: "evt-http-409" }), { maxAttempts: 3 }),
    (error: unknown) =>
      error instanceof MailerApiError &&
      error.kind === "api" &&
      error.statusCode === 409 &&
      !error.message.includes(SERVER_INJECTED_KEY),
  );
  assert.equal(requests, 1);
});
