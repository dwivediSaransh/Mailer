using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Consent;
using Mailer.Domain.Consent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Mailer.Api.Endpoints;

/// <summary>
/// Maps the unauthenticated recipient unsubscribe surface:
/// <list type="bullet">
/// <item><description><c>GET /v1/unsubscribe?token=...</c> — read-only token verification and confirmation state.</description></item>
/// <item><description><c>POST /v1/unsubscribe</c> — idempotent RFC 8058 one-click and preference-center consent withdrawal.</description></item>
/// </list>
/// Neither route requires caller API-key authentication because verification is bound to the
/// AES-256-GCM authenticated opaque token issued by <see cref="UnsubscribeTokenService"/>.
/// Composition roots supply <see cref="UnsubscribeTokenService"/> and
/// <see cref="IUnsubscribeConsentWriter"/>; missing dependencies fail closed with 503.
/// </summary>
public static class UnsubscribeEndpoints
{
    /// <summary>The unsubscribe route path.</summary>
    public const string Path = "/v1/unsubscribe";

    /// <summary>RFC 9457 problem type for an expired unsubscribe token (HTTP 410).</summary>
    public const string ExpiredTokenProblemType = "urn:mailer:problem:unsubscribe-token-expired";

    /// <summary>Maximum accepted request body size for POST /v1/unsubscribe (16 KiB).</summary>
    public const int MaxRequestBodyBytes = 16 * 1024;

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Request body accepted by <c>POST /v1/unsubscribe</c> for JSON preference-center submissions.
    /// </summary>
    public sealed record UnsubscribePostRequest(string? Token, string? Reason = null);

    /// <summary>
    /// Outcome returned by <c>GET /v1/unsubscribe</c> without mutating consent or redeeming the token.
    /// Exposes no recipient PII or tenancy identifiers.
    /// </summary>
    public sealed record UnsubscribeConfirmationResponse(
        string Status,
        string Purpose,
        string Action,
        DateTimeOffset ExpiresAt,
        bool AlreadyUnsubscribed);

    /// <summary>
    /// Outcome returned by <c>POST /v1/unsubscribe</c> after idempotent consent withdrawal.
    /// Exposes no recipient PII or tenancy identifiers.
    /// </summary>
    public sealed record UnsubscribeActionResponse(
        string Status,
        string Purpose,
        string Action,
        bool IdempotentReplay,
        DateTimeOffset WithdrawnAt);

    /// <summary>
    /// Result of persisting a consent withdrawal through <see cref="IUnsubscribeConsentWriter"/>.
    /// </summary>
    public sealed record ConsentWithdrawalOutcome(
        bool Accepted,
        bool AlreadyWithdrawn,
        DateTimeOffset WithdrawnAt,
        string? RejectionReason = null);

    /// <summary>
    /// Composition seam for reading and idempotently withdrawing consent without coupling
    /// <c>Mailer.Api</c> directly to a persistence assembly.
    /// </summary>
    public interface IUnsubscribeConsentWriter
    {
        Task<bool> IsWithdrawnAsync(
            UnsubscribeTokenPayload payload,
            CancellationToken cancellationToken = default);

        Task<ConsentWithdrawalOutcome> WithdrawIdempotentAsync(
            UnsubscribeTokenPayload payload,
            string withdrawalSource,
            string? withdrawalReason,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Maps <c>GET /v1/unsubscribe</c> and <c>POST /v1/unsubscribe</c> as anonymous endpoints.
    /// </summary>
    public static IEndpointRouteBuilder MapUnsubscribeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapGet(Path, GetConfirmationAsync)
            .AllowAnonymous()
            .WithName("GetUnsubscribeConfirmation");

        endpoints
            .MapPost(Path, PostUnsubscribeAsync)
            .AllowAnonymous()
            .WithName("PostUnsubscribe");

        return endpoints;
    }

    private static async Task<IResult> GetConfirmationAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var tokenService = context.RequestServices.GetService<UnsubscribeTokenService>();
        if (tokenService is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Unsubscribe verification is not configured.",
                Path,
                context);
        }

        var token = context.Request.Query["token"].ToString();
        var verification = tokenService.Verify(token);
        if (verification.Status == UnsubscribeTokenVerificationStatus.Expired)
        {
            return ApiProblem.Problem(
                StatusCodes.Status410Gone,
                ExpiredTokenProblemType,
                "Token expired",
                "The unsubscribe token has expired.",
                Path,
                context);
        }

        if (!verification.IsValid || verification.Payload is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Invalid token",
                "The unsubscribe token is missing, malformed, or invalid.",
                Path,
                context);
        }

        var payload = verification.Payload;
        var consentWriter = context.RequestServices.GetService<IUnsubscribeConsentWriter>();
        var alreadyUnsubscribed = consentWriter is not null
            && await consentWriter.IsWithdrawnAsync(payload, cancellationToken).ConfigureAwait(false);

        return Results.Ok(new UnsubscribeConfirmationResponse(
            alreadyUnsubscribed ? "unsubscribed" : "valid",
            payload.Purpose,
            payload.Action.ToString(),
            payload.ExpiresAt,
            alreadyUnsubscribed));
    }

    private static async Task<IResult> PostUnsubscribeAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var tokenService = context.RequestServices.GetService<UnsubscribeTokenService>();
        var consentWriter = context.RequestServices.GetService<IUnsubscribeConsentWriter>();
        if (tokenService is null || consentWriter is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status503ServiceUnavailable,
                ApiProblem.PrecommitUnavailable,
                "Service unavailable",
                "Unsubscribe processing is not configured.",
                Path,
                context);
        }

        if (context.Request.ContentLength is long contentLength && contentLength > MaxRequestBodyBytes)
        {
            return ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"The unsubscribe request body exceeds the {MaxRequestBodyBytes}-byte limit.",
                Path,
                context);
        }

        var (token, reason, bodyError) = await ExtractPostParametersAsync(context, cancellationToken)
            .ConfigureAwait(false);
        if (bodyError is not null)
        {
            return bodyError;
        }

        ConsentWithdrawalOutcome? withdrawalOutcome = null;
        string? rejectedDetail = null;

        var redemption = await tokenService.RedeemAsync(
            token,
            async (payload, ct) =>
            {
                var source = ResolveWithdrawalSource(payload.Action);
                var outcome = await consentWriter
                    .WithdrawIdempotentAsync(payload, source, reason, ct)
                    .ConfigureAwait(false);
                if (!outcome.Accepted)
                {
                    rejectedDetail = outcome.RejectionReason ?? "Consent withdrawal was rejected.";
                    throw new ConsentWithdrawalRejectedException(rejectedDetail);
                }

                withdrawalOutcome = outcome;
            },
            cancellationToken).ConfigureAwait(false);

        if (redemption.Status == UnsubscribeRedemptionStatus.Expired)
        {
            return ApiProblem.Problem(
                StatusCodes.Status410Gone,
                ExpiredTokenProblemType,
                "Token expired",
                "The unsubscribe token has expired.",
                Path,
                context);
        }

        if (!redemption.IsSuccess || redemption.Payload is null)
        {
            return ApiProblem.Problem(
                StatusCodes.Status400BadRequest,
                ApiProblem.InvalidRequest,
                "Invalid token",
                "The unsubscribe token is missing, malformed, or invalid.",
                Path,
                context);
        }

        var redeemedPayload = redemption.Payload;
        var withdrawnAt = withdrawalOutcome?.WithdrawnAt ?? DateTimeOffset.UtcNow;
        var isReplay = redemption.IsIdempotentReplay || (withdrawalOutcome?.AlreadyWithdrawn ?? false);

        return Results.Ok(new UnsubscribeActionResponse(
            "unsubscribed",
            redeemedPayload.Purpose,
            redeemedPayload.Action.ToString(),
            isReplay,
            withdrawnAt));
    }

    private static async Task<(string? Token, string? Reason, IResult? Error)> ExtractPostParametersAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var queryToken = context.Request.Query["token"].ToString();
        string? bodyToken = null;
        string? reason = null;

        var bodyText = await ReadBoundedBodyAsync(context, MaxRequestBodyBytes, cancellationToken)
            .ConfigureAwait(false);
        if (bodyText is null)
        {
            var tooLarge = ApiProblem.Problem(
                StatusCodes.Status413PayloadTooLarge,
                ApiProblem.PayloadTooLarge,
                "Payload too large",
                $"The unsubscribe request body exceeds the {MaxRequestBodyBytes}-byte limit.",
                Path,
                context);
            return (null, null, tooLarge);
        }

        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            var contentType = context.Request.ContentType ?? string.Empty;
            if (contentType.Contains("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                var form = ParseFormUrlEncoded(bodyText);
                form.TryGetValue("token", out bodyToken);
                form.TryGetValue("reason", out reason);
            }
            else if (contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                     || bodyText.TrimStart().StartsWith('{'))
            {
                try
                {
                    var dto = JsonSerializer.Deserialize<UnsubscribePostRequest>(bodyText, RequestJson);
                    bodyToken = dto?.Token;
                    reason = dto?.Reason;
                }
                catch (JsonException)
                {
                    var badJson = ApiProblem.Problem(
                        StatusCodes.Status400BadRequest,
                        ApiProblem.InvalidRequest,
                        "Validation failed",
                        "The request body must be a valid JSON object.",
                        Path,
                        context);
                    return (null, null, badJson);
                }
            }
        }

        var effectiveToken = !string.IsNullOrWhiteSpace(bodyToken) ? bodyToken : queryToken;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            reason = reason.Trim();
            if (reason.Length > ConsentRecord.MaxReasonLength)
            {
                var invalidReason = ApiProblem.Problem(
                    StatusCodes.Status400BadRequest,
                    ApiProblem.InvalidRequest,
                    "Validation failed",
                    $"Reason must not exceed {ConsentRecord.MaxReasonLength} characters.",
                    Path,
                    context);
                return (null, null, invalidReason);
            }
        }
        else
        {
            reason = null;
        }

        return (effectiveToken, reason, null);
    }

    private static async Task<string?> ReadBoundedBodyAsync(
        HttpContext context,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        var total = 0;

        while (true)
        {
            var read = await context.Request.Body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.Length == 0
            ? string.Empty
            : Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static Dictionary<string, string> ParseFormUrlEncoded(string body)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var pairs = body.Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in pairs)
        {
            var eqIndex = pair.IndexOf('=');
            if (eqIndex <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(pair[..eqIndex].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(eqIndex + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }

    private static string ResolveWithdrawalSource(UnsubscribeTokenAction action) => action switch
    {
        UnsubscribeTokenAction.OneClickUnsubscribe => "one-click-unsubscribe",
        UnsubscribeTokenAction.PreferenceCenter => "preference-center",
        _ => "unsubscribe-endpoint"
    };

    private sealed class ConsentWithdrawalRejectedException : Exception
    {
        public ConsentWithdrawalRejectedException(string message) : base(message) { }
    }
}
