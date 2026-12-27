using System;

namespace Mailer.Application.Dispatch;

/// <summary>
/// Traffic classification for dispatch policy evaluation.
/// <see cref="IncumbentDefault"/> preserves the existing transactional behavior.
/// </summary>
public enum SecurityMailClass
{
    /// <summary>Incumbent transactional default; standard TTL, priority, and tracking defaults remain.</summary>
    IncumbentDefault = 0,

    /// <summary>One-time password or verification code; requires short TTL, high priority, and no tracking.</summary>
    Otp = 1,

    /// <summary>Security notification; requires bounded TTL, high priority, and no tracking.</summary>
    SecurityNotification = 2
}

/// <summary>
/// Delivery priority assigned to a message before dispatch admission.
/// </summary>
public enum MailPriority
{
    Bulk = 0,
    Normal = 1,
    High = 2,
    Critical = 3
}

/// <summary>
/// Specific reason a security mail admission or recall request was denied.
/// </summary>
public enum SecurityMailDenial
{
    None = 0,
    RejectedInput,
    ExpiredBeforeAdmission,
    TtlRequired,
    TtlExceedsLimit,
    TrackingNotAllowed,
    PriorityTooLow,
    AcceptedCannotBeRecalled
}

/// <summary>
/// Lifecycle state of a message or attempt when a recall is requested.
/// </summary>
public enum SecurityMailRecallStatus
{
    /// <summary>Not yet admitted or handed off to transport; may still be cancelled or expired.</summary>
    PendingAdmission = 0,

    /// <summary>Already accepted by the transport; cannot be recalled.</summary>
    AcceptedByTransport = 1,

    /// <summary>Already in a terminal dispatch state; cannot be recalled.</summary>
    AlreadyTerminal = 2
}

/// <summary>
/// Bounded policy constraints for a <see cref="SecurityMailClass"/>.
/// </summary>
public sealed record SecurityMailConstraints(
    SecurityMailClass MailClass,
    TimeSpan DefaultTtl,
    TimeSpan MaxTtl,
    MailPriority MinimumPriority,
    bool AllowOpenTracking,
    bool AllowClickTracking)
{
    /// <summary>Incumbent transactional defaults: 24h default / 7d max TTL, Normal priority, tracking allowed.</summary>
    public static SecurityMailConstraints IncumbentDefault { get; } = new(
        SecurityMailClass.IncumbentDefault,
        TimeSpan.FromHours(24),
        TimeSpan.FromDays(7),
        MailPriority.Normal,
        AllowOpenTracking: true,
        AllowClickTracking: true);

    /// <summary>Synthetic OTP defaults: 5m default / 15m max TTL, High priority, no open or click tracking.</summary>
    public static SecurityMailConstraints OtpDefault { get; } = new(
        SecurityMailClass.Otp,
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        MailPriority.High,
        AllowOpenTracking: false,
        AllowClickTracking: false);

    /// <summary>Security notification defaults: 30m default / 2h max TTL, High priority, no open or click tracking.</summary>
    public static SecurityMailConstraints SecurityNotificationDefault { get; } = new(
        SecurityMailClass.SecurityNotification,
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2),
        MailPriority.High,
        AllowOpenTracking: false,
        AllowClickTracking: false);
}

/// <summary>
/// Inputs evaluated before dispatch admission for OTP, security, or incumbent transactional mail.
/// </summary>
public sealed record SecurityMailAdmissionRequest(
    SecurityMailClass MailClass,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    MailPriority Priority,
    bool OpenTrackingEnabled,
    bool ClickTrackingEnabled);

/// <summary>
/// Result of evaluating <see cref="SecurityMailPolicy.EvaluateBeforeAdmission"/>.
/// </summary>
public sealed record SecurityMailAdmissionDecision(
    bool IsAllowed,
    SecurityMailClass MailClass,
    SecurityMailDenial Denial,
    DateTimeOffset? EffectiveExpiresAt,
    MailPriority EffectivePriority,
    bool OpenTrackingAllowed,
    bool ClickTrackingAllowed,
    string AuditReason)
{
    /// <summary>True when admission must be refused before transport handoff.</summary>
    public bool IsDenied => !IsAllowed;
}

/// <summary>
/// Result of evaluating whether an attempt or message can be recalled.
/// </summary>
public sealed record SecurityMailRecallDecision(
    bool CanRecall,
    SecurityMailDenial Denial,
    string AuditReason);

/// <summary>
/// Enforces OTP expiry, short TTL, priority, and no-tracking constraints before dispatch admission,
/// prevents recall of already-accepted handoffs, and preserves the incumbent transactional default.
/// </summary>
public static class SecurityMailPolicy
{
    /// <summary>
    /// Returns the default <see cref="SecurityMailConstraints"/> for the given mail class.
    /// </summary>
    public static SecurityMailConstraints GetConstraints(SecurityMailClass mailClass) => mailClass switch
    {
        SecurityMailClass.IncumbentDefault => SecurityMailConstraints.IncumbentDefault,
        SecurityMailClass.Otp => SecurityMailConstraints.OtpDefault,
        SecurityMailClass.SecurityNotification => SecurityMailConstraints.SecurityNotificationDefault,
        _ => throw new ArgumentOutOfRangeException(nameof(mailClass), mailClass, "Unsupported security mail class.")
    };

    /// <summary>
    /// Evaluates expiry, TTL, tracking, and priority constraints before final dispatch admission.
    /// </summary>
    public static SecurityMailAdmissionDecision EvaluateBeforeAdmission(
        SecurityMailAdmissionRequest request,
        TimeProvider clock,
        SecurityMailConstraints? customConstraints = null)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (clock is null)
        {
            throw new ArgumentNullException(nameof(clock));
        }

        var constraints = customConstraints ?? GetConstraints(request.MailClass);

        if (constraints.MailClass != request.MailClass)
        {
            return Denied(
                request,
                SecurityMailDenial.RejectedInput,
                "security_policy_rejected reason=constraints_class_mismatch: custom constraints do not match the requested mail class.");
        }

        if (constraints.DefaultTtl <= TimeSpan.Zero || constraints.MaxTtl < constraints.DefaultTtl)
        {
            return Denied(
                request,
                SecurityMailDenial.RejectedInput,
                "security_policy_rejected reason=invalid_ttl_bounds: policy TTL bounds must be positive with MaxTtl >= DefaultTtl.");
        }

        if (request.CreatedAt == default)
        {
            return Denied(
                request,
                SecurityMailDenial.RejectedInput,
                "security_policy_rejected reason=created_at_required: an explicit CreatedAt timestamp is required.");
        }

        if (!Enum.IsDefined(request.Priority))
        {
            return Denied(
                request,
                SecurityMailDenial.RejectedInput,
                "security_policy_rejected reason=priority_invalid: the requested priority is not defined.");
        }

        DateTimeOffset effectiveExpiresAt;
        if (request.ExpiresAt is null)
        {
            if (request.MailClass == SecurityMailClass.Otp)
            {
                return Denied(
                    request,
                    SecurityMailDenial.TtlRequired,
                    "security_policy_denied denial=ttl_required class=Otp: OTP messages require an explicit short expiry timestamp.");
            }

            effectiveExpiresAt = request.CreatedAt + constraints.DefaultTtl;
        }
        else
        {
            effectiveExpiresAt = request.ExpiresAt.Value;
            var requestedTtl = effectiveExpiresAt - request.CreatedAt;
            if (requestedTtl <= TimeSpan.Zero)
            {
                return Denied(
                    request,
                    SecurityMailDenial.RejectedInput,
                    "security_policy_rejected reason=expiry_not_after_creation: ExpiresAt must be strictly after CreatedAt.");
            }

            if (requestedTtl > constraints.MaxTtl)
            {
                return Denied(
                    request,
                    SecurityMailDenial.TtlExceedsLimit,
                    $"security_policy_denied denial=ttl_exceeds_limit class={request.MailClass} requested_ttl_seconds={requestedTtl.TotalSeconds:F0} max_ttl_seconds={constraints.MaxTtl.TotalSeconds:F0}: requested TTL exceeds the bounded maximum.");
            }
        }

        if ((!constraints.AllowOpenTracking && request.OpenTrackingEnabled) ||
            (!constraints.AllowClickTracking && request.ClickTrackingEnabled))
        {
            return Denied(
                request,
                SecurityMailDenial.TrackingNotAllowed,
                $"security_policy_denied denial=tracking_not_allowed class={request.MailClass} open_tracking={request.OpenTrackingEnabled} click_tracking={request.ClickTrackingEnabled}: tracking is prohibited for this mail class.");
        }

        if (request.Priority < constraints.MinimumPriority)
        {
            return Denied(
                request,
                SecurityMailDenial.PriorityTooLow,
                $"security_policy_denied denial=priority_too_low class={request.MailClass} priority={request.Priority} minimum_priority={constraints.MinimumPriority}: priority is below the class minimum.");
        }

        var now = clock.GetUtcNow();
        if (effectiveExpiresAt <= now)
        {
            return Denied(
                request,
                SecurityMailDenial.ExpiredBeforeAdmission,
                $"security_policy_denied denial=expired_before_admission class={request.MailClass} expires_at={effectiveExpiresAt:O} now={now:O}: message expired before dispatch admission.");
        }

        return new SecurityMailAdmissionDecision(
            IsAllowed: true,
            MailClass: request.MailClass,
            Denial: SecurityMailDenial.None,
            EffectiveExpiresAt: effectiveExpiresAt,
            EffectivePriority: request.Priority,
            OpenTrackingAllowed: constraints.AllowOpenTracking && request.OpenTrackingEnabled,
            ClickTrackingAllowed: constraints.AllowClickTracking && request.ClickTrackingEnabled,
            AuditReason: $"security_policy_allowed class={request.MailClass} priority={request.Priority} expires_at={effectiveExpiresAt:O} open_tracking={constraints.AllowOpenTracking && request.OpenTrackingEnabled} click_tracking={constraints.AllowClickTracking && request.ClickTrackingEnabled}");
    }

    /// <summary>
    /// Evaluates whether a message or attempt may be recalled. Once accepted by transport or terminal,
    /// a handoff cannot be recalled.
    /// </summary>
    public static SecurityMailRecallDecision EvaluateRecall(SecurityMailRecallStatus status) => status switch
    {
        SecurityMailRecallStatus.PendingAdmission => new SecurityMailRecallDecision(
            CanRecall: true,
            Denial: SecurityMailDenial.None,
            AuditReason: "recall_allowed status=PendingAdmission: message has not been handed off to transport and may be cancelled before admission."),

        SecurityMailRecallStatus.AcceptedByTransport or SecurityMailRecallStatus.AlreadyTerminal => new SecurityMailRecallDecision(
            CanRecall: false,
            Denial: SecurityMailDenial.AcceptedCannotBeRecalled,
            AuditReason: $"recall_denied status={status} denial=accepted_cannot_be_recalled: an accepted or terminal transport handoff cannot be recalled."),

        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unsupported recall status.")
    };

    private static SecurityMailAdmissionDecision Denied(
        SecurityMailAdmissionRequest request,
        SecurityMailDenial denial,
        string auditReason) =>
        new(
            IsAllowed: false,
            MailClass: request.MailClass,
            Denial: denial,
            EffectiveExpiresAt: null,
            EffectivePriority: request.Priority,
            OpenTrackingAllowed: false,
            ClickTrackingAllowed: false,
            AuditReason: auditReason);
}
