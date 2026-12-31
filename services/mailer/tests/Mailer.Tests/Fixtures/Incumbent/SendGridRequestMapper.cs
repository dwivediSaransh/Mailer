using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Intake;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.Incumbent;

/// <summary>
/// Vendor-shaped DTOs for the documented SendGrid v3 <c>/v3/mail/send</c> subset.
/// Kept strictly inside the test assembly so core projects remain free of vendor types.
/// </summary>
public sealed record SendGridEmailAddress(string Email, string? Name = null);

public sealed record SendGridPersonalization
{
    public IReadOnlyList<SendGridEmailAddress>? To { get; init; }

    public IReadOnlyList<SendGridEmailAddress>? Cc { get; init; }

    public IReadOnlyList<SendGridEmailAddress>? Bcc { get; init; }

    public string? Subject { get; init; }

    public IReadOnlyDictionary<string, string>? DynamicTemplateData { get; init; }

    public IReadOnlyDictionary<string, string>? Substitutions { get; init; }

    public IReadOnlyDictionary<string, string>? CustomArgs { get; init; }

    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public long? SendAt { get; init; }
}

public sealed record SendGridContent(string Type, string Value);

public sealed record SendGridAttachment(string Content, string Filename, string? Type = null);

public sealed record SendGridMailRequest
{
    public SendGridEmailAddress? From { get; init; }

    public IReadOnlyList<SendGridPersonalization>? Personalizations { get; init; }

    public string? TemplateId { get; init; }

    public string? Subject { get; init; }

    public IReadOnlyList<SendGridContent>? Content { get; init; }

    public IReadOnlyList<SendGridAttachment>? Attachments { get; init; }

    public long? SendAt { get; init; }

    public string? IpPoolName { get; init; }

    public bool HasMailSettings { get; init; }

    public bool HasTrackingSettings { get; init; }
}

/// <summary>
/// Synthetic response snapshot from a SendGrid v3 <c>/v3/mail/send</c> call.
/// </summary>
public sealed record SendGridResponseSnapshot
{
    public int? StatusCode { get; init; }

    public string? MessageIdHeader { get; init; }

    public TimeSpan? RetryAfter { get; init; }

    public string? ErrorMessage { get; init; }

    public bool TimedOutAfterWrite { get; init; }
}

/// <summary>
/// Server-owned context required to map an incumbent request into a neutral scoped message.
/// Selection and credential setup are intentionally excluded.
/// </summary>
public sealed record SendGridMappingContext
{
    public required Scope Scope { get; init; }

    public required string SenderIdentityId { get; init; }

    public required string ExpectedFromEmail { get; init; }

    public required int TemplateVersion { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public string? CorrelationId { get; init; }

    public RecipientValidationMode RecipientMode { get; init; } = RecipientValidationMode.Local;
}

/// <summary>
/// Neutral mapped message bound to its server-derived <see cref="Scope"/>.
/// </summary>
public sealed record SendGridMappedMessage(Scope Scope, MessageIntakeDto IntakeMessage);

/// <summary>
/// Neutral transport receipt bound to its server-derived <see cref="Scope"/> and attempt id.
/// </summary>
public sealed record SendGridScopedReceipt(Scope Scope, string AttemptId, SubmissionResult Result);

/// <summary>
/// Maps the documented SendGrid v3 transactional template subset to neutral Mailer contracts
/// (<see cref="MessageIntakeDto"/> and <see cref="SubmissionResult"/>) and fails closed on
/// unsupported, spoofed, or ambiguous inputs. Local fixture only.
/// </summary>
public static class SendGridRequestMapper
{
    private const int MaxHeaderIdLength = 256;

    public static SendGridMappedMessage MapToNeutralMessage(
        SendGridMailRequest request,
        SendGridMappingContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        ValidateContext(context);
        RejectUnsupportedRequestFeatures(request);

        string fromEmail = ValidateBareAddress(request.From?.Email, "From.Email");
        if (!string.Equals(fromEmail, context.ExpectedFromEmail.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "Request From.Email does not match the scoped verified sender identity.",
                nameof(request));
        }

        if (request.Personalizations is null || request.Personalizations.Count != 1)
        {
            throw new ArgumentException(
                "Exactly one personalization is required; multi-personalization broadcasts are unsupported.",
                nameof(request));
        }

        SendGridPersonalization personalization = request.Personalizations[0]
            ?? throw new ArgumentException("Personalization entry must not be null.", nameof(request));

        RejectUnsupportedPersonalizationFeatures(personalization);

        string templateId = ValidateTemplateId(request.TemplateId);
        IList<MessageRecipientDto> recipients = MapRecipients(personalization.To, context.RecipientMode);
        IReadOnlyDictionary<string, string> variables = MapVariables(personalization.DynamicTemplateData);

        var intake = new MessageIntakeDto
        {
            SenderIdentityId = context.SenderIdentityId,
            Recipients = recipients,
            TemplateId = templateId,
            TemplateVersion = context.TemplateVersion,
            Variables = variables,
            ExpiresAt = context.ExpiresAt,
            CorrelationId = context.CorrelationId
        };

        return new SendGridMappedMessage(context.Scope, intake);
    }

    public static SendGridScopedReceipt MapToScopedReceipt(
        SendGridResponseSnapshot response,
        Scope scope,
        string transportInstanceId,
        string attemptId)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("A valid non-default Scope is required.", nameof(scope));
        }

        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        if (string.IsNullOrWhiteSpace(attemptId))
        {
            throw new ArgumentException("AttemptId is required.", nameof(attemptId));
        }

        SubmissionResult result = MapSubmissionResult(response, transportInstanceId.Trim());
        SubmissionResult.Invariants.Validate(result);

        return new SendGridScopedReceipt(scope, attemptId.Trim(), result);
    }

    private static SubmissionResult MapSubmissionResult(
        SendGridResponseSnapshot response,
        string transportInstanceId)
    {
        string? sanitizedDiagnostic = SanitizeDiagnostic(response.ErrorMessage);

        if (response.TimedOutAfterWrite || response.StatusCode is null)
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = sanitizedDiagnostic ?? "ambiguous_handoff_timeout",
                PhaseEvidence = "sendgrid_v3_ambiguous_after_write"
            };
        }

        int status = response.StatusCode.Value;

        if (status == 202)
        {
            if (IsValidReceiptId(response.MessageIdHeader))
            {
                return new SubmissionResult
                {
                    Outcome = SubmissionOutcome.AcceptedByTransport,
                    TransportInstanceId = transportInstanceId,
                    TransportReceiptId = response.MessageIdHeader!.Trim(),
                    PhaseEvidence = "sendgrid_v3_202_accepted"
                };
            }

            // 202 without a valid X-Message-Id is ambiguous and must not claim acceptance.
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = "accepted_status_missing_valid_message_id",
                PhaseEvidence = "sendgrid_v3_202_missing_receipt"
            };
        }

        if (status == 429)
        {
            TimeSpan? retryAfter = response.RetryAfter is { TotalSeconds: > 0 } delay ? delay : null;
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedTransient,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = sanitizedDiagnostic ?? "rate_limited_429",
                PhaseEvidence = "sendgrid_v3_429_throttled",
                RetryAfter = retryAfter
            };
        }

        if (status is 401 or 403)
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = sanitizedDiagnostic ?? $"policy_blocked_{status}",
                PhaseEvidence = $"sendgrid_v3_{status}_blocked"
            };
        }

        if (status is 400 or 413 or 422)
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.NotAcceptedPermanent,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = sanitizedDiagnostic ?? $"permanent_reject_{status}",
                PhaseEvidence = $"sendgrid_v3_{status}_rejected"
            };
        }

        if (status is 500 or 502 or 503 or 504)
        {
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = transportInstanceId,
                ProviderDiagnostic = sanitizedDiagnostic ?? $"ambiguous_server_status_{status}",
                PhaseEvidence = $"sendgrid_v3_{status}_ambiguous"
            };
        }

        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = transportInstanceId,
            ProviderDiagnostic = sanitizedDiagnostic ?? $"unrecognized_status_{status}",
            PhaseEvidence = $"sendgrid_v3_{status}_unknown"
        };
    }

    private static void ValidateContext(SendGridMappingContext context)
    {
        if (context.Scope.Equals(default(Scope)))
        {
            throw new ArgumentException("A valid non-default Scope is required.", nameof(context));
        }

        if (string.IsNullOrWhiteSpace(context.SenderIdentityId))
        {
            throw new ArgumentException("SenderIdentityId is required.", nameof(context));
        }

        ValidateBareAddress(context.ExpectedFromEmail, nameof(context.ExpectedFromEmail));

        if (context.TemplateVersion <= 0)
        {
            throw new ArgumentException("TemplateVersion must be positive.", nameof(context));
        }
    }

    private static void RejectUnsupportedRequestFeatures(SendGridMailRequest request)
    {
        if (request.Content is { Count: > 0 })
        {
            throw new ArgumentException(
                "Raw inline content is unsupported; only approved template_id requests are allowed.",
                nameof(request));
        }

        if (request.Attachments is { Count: > 0 })
        {
            throw new ArgumentException("Attachments are unsupported in the transactional subset.", nameof(request));
        }

        if (request.SendAt is not null)
        {
            throw new ArgumentException("Scheduled send_at is unsupported.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.IpPoolName))
        {
            throw new ArgumentException("Caller-selected ip_pool_name is unsupported.", nameof(request));
        }

        if (request.HasMailSettings || request.HasTrackingSettings)
        {
            throw new ArgumentException("mail_settings and tracking_settings are unsupported.", nameof(request));
        }

        if (!string.IsNullOrWhiteSpace(request.Subject))
        {
            throw new ArgumentException("Top-level subject override is unsupported for template requests.", nameof(request));
        }
    }

    private static void RejectUnsupportedPersonalizationFeatures(SendGridPersonalization personalization)
    {
        if (personalization.Cc is { Count: > 0 } || personalization.Bcc is { Count: > 0 })
        {
            throw new ArgumentException("Cc and Bcc recipients are unsupported.", nameof(personalization));
        }

        if (personalization.SendAt is not null)
        {
            throw new ArgumentException("Personalization send_at is unsupported.", nameof(personalization));
        }

        if (personalization.Substitutions is { Count: > 0 })
        {
            throw new ArgumentException("Legacy substitutions are unsupported; use dynamic_template_data.", nameof(personalization));
        }

        if (personalization.Headers is { Count: > 0 })
        {
            throw new ArgumentException("Custom headers are unsupported.", nameof(personalization));
        }

        if (personalization.CustomArgs is { Count: > 0 })
        {
            throw new ArgumentException("Custom args are unsupported.", nameof(personalization));
        }

        if (!string.IsNullOrWhiteSpace(personalization.Subject))
        {
            throw new ArgumentException("Personalization subject override is unsupported for template requests.", nameof(personalization));
        }
    }

    private static IList<MessageRecipientDto> MapRecipients(
        IReadOnlyList<SendGridEmailAddress>? to,
        RecipientValidationMode mode)
    {
        if (to is null || to.Count == 0)
        {
            throw new ArgumentException("Personalization.To must contain at least one recipient.", nameof(to));
        }

        var addresses = new List<string>(to.Count);
        foreach (SendGridEmailAddress entry in to)
        {
            if (entry is null)
            {
                throw new ArgumentException("Recipient entry must not be null.", nameof(to));
            }

            if (!string.IsNullOrWhiteSpace(entry.Name))
            {
                throw new ArgumentException("Display names on recipients are unsupported; provide bare email addresses.", nameof(to));
            }

            addresses.Add(entry.Email);
        }

        RecipientValidationResult validation = RecipientValidator.Validate(addresses, mode);
        if (!validation.IsValid || validation.Recipients is null)
        {
            throw new ArgumentException($"Recipient validation failed ({validation.Status}): {validation.Reason}", nameof(to));
        }

        return validation.Recipients
            .Select(address => new MessageRecipientDto { Address = address })
            .ToList();
    }

    private static IReadOnlyDictionary<string, string> MapVariables(
        IReadOnlyDictionary<string, string>? data)
    {
        if (data is null || data.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        if (data.Count > Message.MaxVariables)
        {
            throw new ArgumentException(
                $"dynamic_template_data exceeds the maximum of {Message.MaxVariables} variables.",
                nameof(data));
        }

        var copy = new Dictionary<string, string>(data.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in data)
        {
            if (string.IsNullOrWhiteSpace(entry.Key))
            {
                throw new ArgumentException("Variable keys must not be blank.", nameof(data));
            }

            if (entry.Value is null)
            {
                throw new ArgumentException($"Variable '{entry.Key}' must not be null.", nameof(data));
            }

            if (entry.Value.Length > Message.MaxVariableValueLength)
            {
                throw new ArgumentException(
                    $"Variable '{entry.Key}' exceeds {Message.MaxVariableValueLength} characters.",
                    nameof(data));
            }

            copy[entry.Key] = entry.Value;
        }

        return copy;
    }

    private static string ValidateTemplateId(string? templateId)
    {
        if (string.IsNullOrWhiteSpace(templateId))
        {
            throw new ArgumentException("TemplateId is required.", nameof(templateId));
        }

        string trimmed = templateId.Trim();
        if (trimmed.Length > Message.MaxTemplateIdLength || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException("TemplateId is malformed or exceeds maximum length.", nameof(templateId));
        }

        return trimmed;
    }

    private static string ValidateBareAddress(string? email, string paramName)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            throw new ArgumentException($"{paramName} is required.", paramName);
        }

        string trimmed = email.Trim();
        if (trimmed.Length > Recipient.MaxAddressLength
            || trimmed.Any(char.IsWhiteSpace)
            || trimmed.Any(char.IsControl)
            || trimmed.Any(c => c is ',' or ';' or '<' or '>' or '"' or '\\'))
        {
            throw new ArgumentException($"{paramName} must be a single bare email address.", paramName);
        }

        int at = trimmed.IndexOf('@');
        if (at <= 0 || at != trimmed.LastIndexOf('@') || at == trimmed.Length - 1)
        {
            throw new ArgumentException($"{paramName} must contain a valid local part and domain.", paramName);
        }

        return trimmed;
    }

    private static bool IsValidReceiptId(string? receiptId)
    {
        if (string.IsNullOrWhiteSpace(receiptId))
        {
            return false;
        }

        string trimmed = receiptId.Trim();
        return trimmed.Length <= MaxHeaderIdLength
            && !trimmed.Any(char.IsWhiteSpace)
            && !trimmed.Any(char.IsControl);
    }

    private static string? SanitizeDiagnostic(string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return null;
        }

        string singleLine = new string(errorMessage
            .Trim()
            .Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray());

        return singleLine.Length <= SubmissionResult.Invariants.MaxDiagnosticLength
            ? singleLine
            : singleLine[..SubmissionResult.Invariants.MaxDiagnosticLength];
    }
}
