using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0314: In-process HTTP contract fixture for the Postal <c>send/raw</c> candidate
/// (local companion for MLR-0225 while external/lab evidence is pending).
/// <para>
/// Documented Postal HTTP API subset exercised (Postal Developer API:
/// <c>POST /api/v1/send/raw</c>):
/// <list type="bullet">
///   <item><description>Auth header: <c>X-Server-API-Key</c> (server-scoped credential, redacted from diagnostics).</description></item>
///   <item><description>Request JSON: <c>mail_from</c>, <c>rcpt_to</c> (exactly one recipient), and <c>data</c> (Base64 raw RFC 5322 MIME).</description></item>
///   <item><description>Response JSON: <c>status</c> (<c>success</c> / <c>error</c>), <c>data.message_id</c>, <c>data.messages[recipient].id</c>, <c>data.messages[recipient].token</c>, and error <c>data.code</c> / <c>data.message</c>.</description></item>
/// </list>
/// </para>
/// <para>
/// All mapping and the in-process <see cref="HttpMessageHandler"/> stub live strictly inside
/// the test assembly. No sockets, real credentials, or runtime candidate selection are used.
/// </para>
/// </summary>
public sealed class PostalCandidateContractTests
{
    private const string TransportInstanceId = "postal_lab_fixture_1";
    private const string StubBaseUrl = "https://postal.fixture.invalid";
    private const string StubReturnPath = "bounces@postal-sender.invalid";
    private const string StubServerApiKey = "stub-postal-server-key-fixture-0001";

    private static TransportSubmission CreateRequest(string recipientAddress = "recipient@postal-rcpt.invalid") => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_postal_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = recipientAddress,
        },
        ContentRef = "content_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes(
            "From: sender@postal-sender.invalid\r\n" +
            $"To: {recipientAddress}\r\n" +
            "Subject: Postal fixture contract\r\n\r\n" +
            "Hello from Postal fixture."),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture",
        },
    };

    private static PostalCandidateClient CreateClient(
        StubPostalHttpMessageHandler handler,
        string? serverApiKey = StubServerApiKey)
    {
        var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = new Uri(StubBaseUrl, UriKind.Absolute),
        };
        var options = new PostalCandidateOptions(
            TransportInstanceId,
            StubReturnPath,
            serverApiKey ?? StubServerApiKey);
        return new PostalCandidateClient(httpClient, options);
    }

    [Fact]
    public async Task Success_sends_one_recipient_raw_mime_redacts_auth_and_maps_scoped_receipt()
    {
        var request = CreateRequest("one@postal-rcpt.invalid");
        var handler = new StubPostalHttpMessageHandler((_, _) =>
        {
            string payload = JsonSerializer.Serialize(new
            {
                status = "success",
                time = 0.04,
                flags = new { },
                data = new
                {
                    message_id = "postal-msg-1001",
                    messages = new Dictionary<string, object>
                    {
                        ["one@postal-rcpt.invalid"] = new { id = 4201L, token = "tok_fixture_abc" },
                    },
                },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        PostalCandidateClient client = CreateClient(handler);
        SubmissionResult result = await client.SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Equal($"{TransportInstanceId}:postal-msg-1001:4201", result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.DoesNotContain(StubServerApiKey, result.ProviderDiagnostic ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain(StubServerApiKey, result.PhaseEvidence ?? string.Empty, StringComparison.Ordinal);

        Assert.Equal(1, handler.CallCount);
        CapturedPostalRequest captured = Assert.Single(handler.CapturedRequests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("/api/v1/send/raw", captured.PathAndQuery);
        Assert.Equal(StubServerApiKey, captured.ServerApiKeyHeader);

        using JsonDocument doc = JsonDocument.Parse(captured.Body);
        JsonElement root = doc.RootElement;
        Assert.Equal(StubReturnPath, root.GetProperty("mail_from").GetString());

        JsonElement rcptTo = root.GetProperty("rcpt_to");
        Assert.Equal(JsonValueKind.Array, rcptTo.ValueKind);
        Assert.Equal(1, rcptTo.GetArrayLength());
        Assert.Equal("one@postal-rcpt.invalid", rcptTo[0].GetString());

        string? encodedData = root.GetProperty("data").GetString();
        Assert.NotNull(encodedData);
        Assert.Equal(request.RenderedMime, Convert.FromBase64String(encodedData!));
    }

    [Fact]
    public async Task Success_without_matching_scoped_receipt_is_unknown_and_not_retried()
    {
        var request = CreateRequest("one@postal-rcpt.invalid");
        var handler = new StubPostalHttpMessageHandler((_, _) =>
        {
            string payload = JsonSerializer.Serialize(new
            {
                status = "success",
                data = new
                {
                    message_id = "postal-msg-missing-rcpt",
                    messages = new Dictionary<string, object>
                    {
                        ["other@postal-rcpt.invalid"] = new { id = 9999L, token = "tok_other" },
                    },
                },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Auth_failure_is_policy_blocked_redacts_stub_key_and_does_not_retry()
    {
        var request = CreateRequest();
        var handler = new StubPostalHttpMessageHandler((_, _) =>
        {
            string payload = JsonSerializer.Serialize(new
            {
                status = "error",
                data = new
                {
                    code = "InvalidServerAPIKey",
                    message = $"Rejected X-Server-API-Key {StubServerApiKey}",
                },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        var options = new PostalCandidateOptions(TransportInstanceId, StubReturnPath, StubServerApiKey);
        Assert.DoesNotContain(StubServerApiKey, options.ToString(), StringComparison.Ordinal);

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.PolicyBlocked, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.NotNull(result.ProviderDiagnostic);
        Assert.DoesNotContain(StubServerApiKey, result.ProviderDiagnostic, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", result.ProviderDiagnostic, StringComparison.Ordinal);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Definitive_validation_rejection_is_permanent_and_does_not_retry()
    {
        var request = CreateRequest();
        var handler = new StubPostalHttpMessageHandler((_, _) =>
        {
            string payload = JsonSerializer.Serialize(new
            {
                status = "error",
                data = new
                {
                    code = "ValidationError",
                    message = "Message failed validation before handoff.",
                },
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            });
        });

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Definitive_rate_limit_is_transient_with_retry_after_and_no_blind_retry()
    {
        var request = CreateRequest();
        var handler = new StubPostalHttpMessageHandler((_, _) =>
        {
            string payload = JsonSerializer.Serialize(new
            {
                status = "error",
                data = new
                {
                    code = "RateLimitExceeded",
                    message = "Server rate limit exceeded.",
                },
            });
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return Task.FromResult(response);
        });

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(TimeSpan.FromSeconds(45), result.RetryAfter);
        Assert.Equal(1, handler.CallCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Server_http_failure_after_possible_handoff_is_unknown_and_never_retried(HttpStatusCode statusCode)
    {
        var request = CreateRequest();
        var handler = new StubPostalHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent("{\"status\":\"error\",\"data\":{\"code\":\"InternalError\"}}", Encoding.UTF8, "application/json"),
            }));

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal("http_response_ambiguous", result.PhaseEvidence);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Transport_exception_or_timeout_after_possible_handoff_is_unknown_and_never_retried()
    {
        var request = CreateRequest();
        var networkHandler = new StubPostalHttpMessageHandler((_, _) =>
            throw new HttpRequestException("Simulated connection reset after request write."));

        SubmissionResult networkResult = await CreateClient(networkHandler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(networkResult);
        Assert.Equal(SubmissionOutcome.Unknown, networkResult.Outcome);
        Assert.Null(networkResult.TransportReceiptId);
        Assert.Null(networkResult.RetryAfter);
        Assert.Equal("http_send_ambiguous", networkResult.PhaseEvidence);
        Assert.Equal(1, networkHandler.CallCount);

        var timeoutHandler = new StubPostalHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Simulated HTTP client timeout after possible handoff."));

        SubmissionResult timeoutResult = await CreateClient(timeoutHandler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(timeoutResult);
        Assert.Equal(SubmissionOutcome.Unknown, timeoutResult.Outcome);
        Assert.Null(timeoutResult.TransportReceiptId);
        Assert.Null(timeoutResult.RetryAfter);
        Assert.Equal("http_send_ambiguous", timeoutResult.PhaseEvidence);
        Assert.Equal(1, timeoutHandler.CallCount);
    }

    [Fact]
    public async Task Malformed_http_200_body_is_unknown_and_never_retried()
    {
        var request = CreateRequest();
        var handler = new StubPostalHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{truncated-json", Encoding.UTF8, "application/json"),
            }));

        SubmissionResult result = await CreateClient(handler).SubmitAsync(request, CancellationToken.None);

        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(1, handler.CallCount);
    }

    private sealed record PostalCandidateOptions(
        string TransportInstanceId,
        string ReturnPath,
        string ServerApiKey)
    {
        public override string ToString() =>
            $"PostalCandidateOptions {{ TransportInstanceId = {TransportInstanceId}, ReturnPath = {ReturnPath}, ServerApiKey = [REDACTED] }}";
    }

    private sealed class PostalCandidateClient(HttpClient httpClient, PostalCandidateOptions options) : IEmailTransport
    {
        public async Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            TransportSubmission.Invariants.Validate(request);

            string bodyJson = JsonSerializer.Serialize(new
            {
                mail_from = options.ReturnPath,
                rcpt_to = new[] { request.Recipient.Address },
                data = Convert.ToBase64String(request.RenderedMime),
            });

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/send/raw")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
            };
            httpRequest.Headers.TryAddWithoutValidation("X-Server-API-Key", options.ServerApiKey);

            HttpResponseMessage response;
            try
            {
                response = await httpClient.SendAsync(httpRequest, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.Unknown,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_send_ambiguous",
                    ProviderDiagnostic = Redact(ex.GetType().Name + ": " + ex.Message),
                };
            }

            using (response)
            {
                string rawBody = await response.Content.ReadAsStringAsync(cancellationToken);
                return MapResponse(response, rawBody, request.Recipient.Address);
            }
        }

        private SubmissionResult MapResponse(HttpResponseMessage response, string rawBody, string recipientAddress)
        {
            int statusCode = (int)response.StatusCode;

            if (statusCode >= 500)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.Unknown,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_response_ambiguous",
                    ProviderDiagnostic = Redact($"HTTP {statusCode}"),
                };
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.PolicyBlocked,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_auth_rejected",
                    ProviderDiagnostic = Redact(ExtractErrorDiagnostic(statusCode, rawBody)),
                };
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.NotAcceptedTransient,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_rate_limited",
                    ProviderDiagnostic = Redact(ExtractErrorDiagnostic(statusCode, rawBody)),
                    RetryAfter = response.Headers.RetryAfter?.Delta,
                };
            }

            if (statusCode >= 400 && statusCode < 500)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.NotAcceptedPermanent,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_request_rejected",
                    ProviderDiagnostic = Redact(ExtractErrorDiagnostic(statusCode, rawBody)),
                };
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return MapSuccessBody(rawBody, recipientAddress);
            }

            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = options.TransportInstanceId,
                PhaseEvidence = "http_response_ambiguous",
                ProviderDiagnostic = Redact($"HTTP {statusCode}"),
            };
        }

        private SubmissionResult MapSuccessBody(string rawBody, string recipientAddress)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawBody);
                JsonElement root = doc.RootElement;
                string? status = root.TryGetProperty("status", out JsonElement statusEl) ? statusEl.GetString() : null;
                if (!string.Equals(status, "success", StringComparison.OrdinalIgnoreCase))
                {
                    return new SubmissionResult
                    {
                        Outcome = SubmissionOutcome.Unknown,
                        TransportInstanceId = options.TransportInstanceId,
                        PhaseEvidence = "http_response_ambiguous",
                        ProviderDiagnostic = Redact($"Unexpected 200 status: {status ?? "missing"}"),
                    };
                }

                if (!root.TryGetProperty("data", out JsonElement dataEl) ||
                    !dataEl.TryGetProperty("message_id", out JsonElement messageIdEl))
                {
                    return MissingReceiptResult();
                }

                string? messageId = messageIdEl.GetString();
                if (string.IsNullOrWhiteSpace(messageId) ||
                    !dataEl.TryGetProperty("messages", out JsonElement messagesEl) ||
                    messagesEl.ValueKind != JsonValueKind.Object ||
                    !messagesEl.TryGetProperty(recipientAddress, out JsonElement rcptEl) ||
                    !rcptEl.TryGetProperty("id", out JsonElement rcptIdEl))
                {
                    return MissingReceiptResult();
                }

                string rcptId = rcptIdEl.ValueKind == JsonValueKind.Number
                    ? rcptIdEl.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : rcptIdEl.GetString() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(rcptId))
                {
                    return MissingReceiptResult();
                }

                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.AcceptedByTransport,
                    TransportInstanceId = options.TransportInstanceId,
                    TransportReceiptId = $"{options.TransportInstanceId}:{messageId}:{rcptId}",
                    PhaseEvidence = "http_200_accepted",
                };
            }
            catch (JsonException)
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.Unknown,
                    TransportInstanceId = options.TransportInstanceId,
                    PhaseEvidence = "http_body_malformed",
                    ProviderDiagnostic = "Malformed JSON in HTTP 200 response.",
                };
            }
        }

        private SubmissionResult MissingReceiptResult() => new()
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = options.TransportInstanceId,
            PhaseEvidence = "http_receipt_missing",
            ProviderDiagnostic = "HTTP 200 success lacked a scoped recipient receipt.",
        };

        private static string ExtractErrorDiagnostic(int statusCode, string rawBody)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawBody);
                if (doc.RootElement.TryGetProperty("data", out JsonElement dataEl))
                {
                    string? code = dataEl.TryGetProperty("code", out JsonElement c) ? c.GetString() : null;
                    string? msg = dataEl.TryGetProperty("message", out JsonElement m) ? m.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(msg))
                    {
                        return $"HTTP {statusCode} {code}: {msg}";
                    }
                }
            }
            catch (JsonException)
            {
            }

            return $"HTTP {statusCode}";
        }

        private string Redact(string value)
        {
            string redacted = string.IsNullOrEmpty(options.ServerApiKey)
                ? value
                : value.Replace(options.ServerApiKey, "[REDACTED]", StringComparison.Ordinal);

            return redacted.Length <= SubmissionResult.Invariants.MaxDiagnosticLength
                ? redacted
                : redacted[..SubmissionResult.Invariants.MaxDiagnosticLength];
        }
    }

    private sealed record CapturedPostalRequest(
        HttpMethod Method,
        string PathAndQuery,
        string? ServerApiKeyHeader,
        string Body);

    private sealed class StubPostalHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        public List<CapturedPostalRequest> CapturedRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            CallCount++;
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            string? apiKey = request.Headers.TryGetValues("X-Server-API-Key", out IEnumerable<string>? values)
                ? string.Join(",", values)
                : null;

            CapturedRequests.Add(new CapturedPostalRequest(
                request.Method,
                request.RequestUri?.PathAndQuery ?? string.Empty,
                apiKey,
                body));

            return await responder(request, cancellationToken);
        }
    }
}
