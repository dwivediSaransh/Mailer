using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;

namespace Mailer.Clients.DotNet;

/// <summary>
/// Typed .NET client for the Mailer HTTP v1 API: <c>POST /v1/messages</c> and
/// <c>GET /v1/messages/{messageId}</c>.
/// </summary>
/// <remarks>
/// The client is transport-only. It never contacts a provider, never holds credentials outside
/// the <c>X-Api-Key</c> header, and never logs a key, a body or a response. Every submission
/// carries a single-value <c>Idempotency-Key</c> that the server owns retention for; the caller
/// must reuse the same key when retrying, so a retry after a timeout resolves to the original
/// 202 and message id instead of creating a second message. A timeout or any non-success response
/// raises <see cref="MailerClientException"/> rather than returning a partial or fabricated result.
/// </remarks>
public sealed class MailerClient : IDisposable
{
    private const string ApiKeyHeader = "X-Api-Key";
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;

    /// <summary>
    /// Creates a client with a default handler against <paramref name="baseUrl"/>.
    /// </summary>
    /// <param name="baseUrl">API origin, e.g. <c>http://localhost:5080</c>; any path prefix is preserved.</param>
    /// <param name="apiKey">Server-scoped API key. Required, never optional and never a query value.</param>
    /// <param name="timeout">Optional per-request timeout; defaults to 30 seconds.</param>
    /// <exception cref="ArgumentException">A URL or key is null, empty or whitespace.</exception>
    public MailerClient(string baseUrl, string apiKey, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("A base URL is required.", nameof(baseUrl));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("An API key is required.", nameof(apiKey));
        }

        _http = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/')),
            Timeout = timeout ?? DefaultTimeout,
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(ApiKeyHeader, apiKey);
    }

    /// <summary>
    /// Creates a client over a caller-supplied handler (local fakes and fixtures). The handler is
    /// not disposed by the client.
    /// </summary>
    /// <param name="handler">The HTTP handler to route requests through.</param>
    /// <param name="baseUrl">API origin used to resolve relative routes.</param>
    /// <param name="apiKey">Server-scoped API key.</param>
    /// <param name="timeout">Optional per-request timeout; defaults to 30 seconds.</param>
    public MailerClient(HttpMessageHandler handler, string baseUrl, string apiKey, TimeSpan? timeout = null)
        : this(handler, new Uri(baseUrl.TrimEnd('/')), apiKey, timeout)
    {
    }

    private MailerClient(HttpMessageHandler handler, Uri baseAddress, string apiKey, TimeSpan? timeout)
    {
        _http = new HttpClient(handler) { BaseAddress = baseAddress, Timeout = timeout ?? DefaultTimeout };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(ApiKeyHeader, apiKey);
    }

    /// <summary>
    /// Submits one message and returns the durable acknowledgment. The message is only acknowledged
    /// after the server's commit, so a non-202 is an error, never a queued message.
    /// </summary>
    /// <param name="request">The intake contract payload; no provider identifiers.</param>
    /// <param name="idempotencyKey">
    /// Single-value client key for this submission. Reuse the exact value when retrying after a
    /// timeout or a 503; a changed payload with the same key is rejected with 409.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The persisted message id, queued status, recipient ids and acceptance time.</returns>
    /// <exception cref="ArgumentException"><paramref name="idempotencyKey"/> is null or whitespace.</exception>
    /// <exception cref="MailerClientException">The API rejected or did not complete the submission.</exception>
    public async Task<MessageAcceptedDto> SubmitAsync(
        MessageIntakeDto request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("A non-empty Idempotency-Key is required.", nameof(idempotencyKey));
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/messages")
        {
            Content = JsonContent.Create<MessageIntakeDto>(request, options: JsonOptions),
        };
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

        using HttpResponseMessage response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<MessageAcceptedDto>(JsonOptions, cancellationToken).ConfigureAwait(false)
               ?? throw new MailerClientException(null, null, "The 202 body was empty.", null, false);
    }

    /// <summary>
    /// Reads the scoped status projection for one message. The API exposes the message id and one
    /// projection per recipient only; it carries no aggregate status, template version, expiry or
    /// provider value, so the client returns that body verbatim in shape.
    /// </summary>
    /// <param name="messageId">Opaque server message id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The message id and per-recipient statuses.</returns>
    /// <exception cref="MailerClientException">The API returned a non-success status or the read failed.</exception>
    public async Task<MessageStatusResponse> GetStatusAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{messageId:D}");
        using HttpResponseMessage response = await SendAsync(message, cancellationToken).ConfigureAwait(false);
        await ReadSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<MessageStatusResponse>(JsonOptions, cancellationToken).ConfigureAwait(false)
               ?? throw new MailerClientException(null, null, "The 200 body was empty.", null, false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient.Timeout fired, not the caller's token: the outcome is unknown, so the caller
            // must retry with the same Idempotency-Key. Never surface this as a failure to resend.
            throw new MailerClientException(
                null,
                null,
                $"The Mailer API request timed out after {_http.Timeout}. Retry with the same Idempotency-Key.",
                null,
                isTimeout: true);
        }
    }

    private static async Task ReadSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        ProblemDto? problem = null;
        string? raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                problem = JsonSerializer.Deserialize<ProblemDto>(raw, JsonOptions);
            }
            catch (JsonException)
            {
                problem = null;
            }
        }

        throw new MailerClientException(
            response.StatusCode,
            problem?.Type,
            problem?.Detail,
            problem?.Instance,
            isTimeout: false);
    }

    /// <summary>Disposes the owned HTTP client; caller-supplied handlers are left alone.</summary>
    public void Dispose() => _http.Dispose();

    /// <summary>RFC 9457 problem body as returned by the API.</summary>
    public sealed record ProblemDto(
        string? Type,
        string? Title,
        int? Status,
        string? Detail,
        string? Instance,
        DateTimeOffset? Timestamp);
}

/// <summary>
/// The scoped GET envelope: message id plus the per-recipient projections. Deliberately matches
/// the frozen GET body, not the richer aggregate shape in the shared contracts, because the API
/// does not publish template/expiry/aggregate fields on this route.
/// </summary>
public sealed record MessageStatusResponse(
    string MessageId,
    System.Collections.Generic.IReadOnlyList<RecipientStatusDto> Recipients);

/// <summary>
/// Raised for a non-success API response or an unanswered request. The message carries the status,
/// problem type and detail only; it never contains the API key, the request body or a provider value.
/// </summary>
public sealed class MailerClientException : Exception
{
    /// <summary>
    /// Creates an exception for an HTTP response. A null status means the request did not complete
    /// (for example a client-side timeout), so no HTTP status should be inferred.
    /// </summary>
    public MailerClientException(
        HttpStatusCode? statusCode,
        string? problemType,
        string? detail,
        string? instance,
        bool isTimeout)
        : base(BuildMessage(statusCode, problemType, detail, isTimeout))
    {
        StatusCode = statusCode;
        ProblemType = problemType;
        Detail = detail;
        Instance = instance;
        IsTimeout = isTimeout;
    }

    /// <summary>The HTTP status, or null when no response was received.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>The problem type URI, when the API returned one.</summary>
    public string? ProblemType { get; }

    /// <summary>The problem detail, when the API returned one.</summary>
    public string? Detail { get; }

    /// <summary>The problem instance URI, when the API returned one.</summary>
    public string? Instance { get; }

    /// <summary>True when the request was abandoned by the client timeout; the outcome is unknown.</summary>
    public bool IsTimeout { get; }

    private static string BuildMessage(
        HttpStatusCode? statusCode,
        string? problemType,
        string? detail,
        bool isTimeout)
    {
        if (isTimeout)
        {
            return "The Mailer API request timed out; retry with the same Idempotency-Key.";
        }

        string status = statusCode?.ToString() ?? "no response";
        string type = string.IsNullOrWhiteSpace(problemType) ? "unknown problem type" : problemType;
        return string.IsNullOrWhiteSpace(detail)
            ? $"Mailer API returned {status} ({type})."
            : $"Mailer API returned {status} ({type}): {detail}";
    }
}