using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Shared RFC 9457 problem-details factory and body for the Mailer API. Every rejection the
/// endpoints produce goes through <see cref="Problem"/> so the typed identity, the status, the
/// request instance and a UTC timestamp are always present and no stack trace, provider value,
/// transport receipt or diagnostic text can leak.
/// </summary>
public static class ApiProblem
{
    /// <summary>Malformed or semantically invalid body, header or scope (HTTP 400).</summary>
    public const string InvalidRequest = "urn:mailer:problem:invalid-request";

    /// <summary>Missing, malformed or expired credential (HTTP 401).</summary>
    public const string Unauthenticated = "urn:mailer:problem:unauthenticated";

    /// <summary>The caller's verified sender is outside the credential's scoped grant (HTTP 403).</summary>
    public const string ForbiddenSender = "urn:mailer:problem:forbidden-sender";

    /// <summary>The idempotency key is bound to different content (HTTP 409).</summary>
    public const string IdempotencyConflict = "urn:mailer:problem:idempotency-conflict";

    /// <summary>The request or composed message exceeds a configured size bound (HTTP 413).</summary>
    public const string PayloadTooLarge = "urn:mailer:problem:payload-too-large";

    /// <summary>The scoped quota is exhausted; Retry-After is mandatory (HTTP 429).</summary>
    public const string RateLimited = "urn:mailer:problem:rate-limited";

    /// <summary>A pre-commit dependency is unavailable; no acknowledgment was produced (HTTP 503).</summary>
    public const string PrecommitUnavailable = "urn:mailer:problem:precommit-unavailable";

    /// <summary>
    /// Builds the problem response for <paramref name="status"/>. A positive
    /// <paramref name="retryAfterSeconds"/> sets the mandatory Retry-After hint (429 and any
    /// retryable 503); it is omitted for every other outcome.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    public static IResult Problem(
        int status,
        string type,
        string title,
        string detail,
        string instance,
        HttpContext context,
        int? retryAfterSeconds = null,
        IReadOnlyList<string>? errors = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (retryAfterSeconds is int seconds && seconds > 0)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return Results.Json(
            new ProblemDetails(type, title, status, detail, instance, errors, DateTimeOffset.UtcNow),
            statusCode: status,
            contentType: "application/problem+json");
    }

    /// <summary>
    /// RFC 9457 body. The shape is explicit so the typed identity and status are always present
    /// and optional field-level errors are omitted rather than serialized as null.
    /// </summary>
    public sealed class ProblemDetails
    {
        public ProblemDetails(
            string type,
            string title,
            int status,
            string detail,
            string instance,
            IReadOnlyList<string>? errors,
            DateTimeOffset timestamp)
        {
            Type = type;
            Title = title;
            Status = status;
            Detail = detail;
            Instance = instance;
            Errors = errors is { Count: > 0 } ? errors : null;
            Timestamp = timestamp;
        }

        public string Type { get; }

        public string Title { get; }

        public int Status { get; }

        public string Detail { get; }

        public string Instance { get; }

        public DateTimeOffset Timestamp { get; }

        /// <summary>Field-level validation messages when the rejection has any.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<string>? Errors { get; }
    }
}