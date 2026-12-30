using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Security;
using Mailer.Application.Templates;
using Mailer.Domain.Templates;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;

namespace Mailer.Application.Intake;

/// <summary>
/// Ports the intake service needs that live outside the application core. The composition root
/// supplies implementations; the service itself is pure orchestration and owns no persistence.
/// </summary>
public interface IIntakeQuota
{
    /// <summary>
    /// Reserves <paramref name="units"/> in <paramref name="scope"/> under a deterministic
    /// <paramref name="reservationKey"/>. A repeated key resolves to the existing reservation
    /// without consuming new units, and a denial writes nothing. The implementation must run
    /// inside the same transaction as the intake commit so a failed commit cannot leave a
    /// reservation behind for a message that does not exist.
    /// </summary>
    Task<QuotaReservationResult> ReserveAsync(
        Scope scope,
        string reservationKey,
        int units,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads one immutable published template version and the variable schema that version accepts.
/// </summary>
public interface ITemplateVersionReader
{
    Task<TemplateVersion?> GetPublishedVersionAsync(
        string templateId,
        int templateVersion,
        CancellationToken cancellationToken = default);

    Task<TemplateVariableSchema?> GetSchemaAsync(
        string templateId,
        int templateVersion,
        CancellationToken cancellationToken = default);
}

/// <summary>Resolves one exact published version and its declarations in the authorized intake scope.</summary>
public interface IScopedTemplateVersionReader
{
    Task<(TemplateVersion? Version, TemplateVariableSchema? Schema)> ReadPublishedAsync(
        Scope scope, string templateId, int templateVersion, CancellationToken cancellationToken);
}

/// <summary>Persists a newly accepted render inside the host's intake transaction.</summary>
public interface IIntakeRenderSnapshotWriter
{
    Task StoreAsync(Guid messageId, Scope scope, RenderedContent rendered, CancellationToken cancellationToken);
}

/// <summary>
/// Typed, non-sensitive outcome of rejecting an intake before the durable commit. The transport
/// maps <see cref="StatusCode"/> to the HTTP response and <see cref="ProblemType"/> to the
/// problem-details type; <see cref="RetryAfterSeconds"/> is only non-zero for 429.
/// </summary>
public sealed record IntakeFailure(
    IntakeFailureKind Kind,
    int StatusCode,
    string? ProblemType,
    string Detail,
    int RetryAfterSeconds = 0);

/// <summary>Why an intake was not acknowledged. Every value is fail-closed and non-leaking.</summary>
public enum IntakeFailureKind
{
    None = 0,
    InvalidRequest,
    UnauthenticatedSender,
    ForbiddenSender,
    InvalidHeader,
    EmptyRecipients,
    InvalidRecipient,
    RecipientInjection,
    RecipientLimitExceeded,
    PayloadTooLarge,
    ComposedMessageTooLarge,
    Expired,
    ExpiryTooLong,
    TemplateNotFound,
    TemplateNotPublished,
    TemplateRenderFailed,
    QuotaExceeded,
    QuotaReservationMismatch,
    IdempotencyConflict,
    CommitFailed,
    Internal
}

/// <summary>
/// Result of one intake submission. <see cref="Failure"/> is null only when the durable commit
/// completed and the request was accepted or replayed; the message id and content hash then come
/// from the commit, never from a pre-commit construction.
/// </summary>
public sealed record IntakeOutcome(
    IntakeDecision Decision,
    Guid MessageId,
    string ContentHash,
    DateTimeOffset AcceptedAt,
    IntakeFailure? Failure)
{
    public bool IsAccepted =>
        Failure is null && (Decision == IntakeDecision.Accepted || Decision == IntakeDecision.Duplicate);

    /// <summary>
    /// True when the durable commit reported the key bound to different content: a 409 client
    /// conflict carrying the stored message id and hash, never an acknowledgment.
    /// </summary>
    public bool IsConflict => Failure?.Kind == IntakeFailureKind.IdempotencyConflict;

    public bool IsRejected => Failure is not null;

    /// <summary>The problem-details type for the transport, or null when the intake was acknowledged.</summary>
    public string? ProblemType => Failure?.ProblemType;

    /// <summary>The HTTP status for the transport, or 202 when the intake was acknowledged.</summary>
    public int StatusCode => Failure?.StatusCode ?? 202;

    /// <summary>The mandatory Retry-After hint for 429, zero for every other outcome.</summary>
    public int RetryAfterSeconds => Failure?.RetryAfterSeconds ?? 0;
}

/// <summary>
/// Orchestrates one validated intake submission: sender authorization against the server-issued
/// request scope, recipient and request bounds, template resolution and rendering, expiry
/// resolution, the canonical request hash, the per-stream quota reservation and the atomic
/// durable commit. It replies only after the commit completes, and a commit failure is reported
/// as 503 rather than as an accepted message.
///
/// Ordering guarantees:
/// - The sender is authorized before anything is rendered or reserved; an unauthenticated or
///   foreign sender produces no side effect.
/// - Every limit, expiry and idempotency-key rejection happens before the quota reservation,
///   so a denied request never consumes a unit.
/// - The quota reservation is made with a deterministic key derived from the scope and the
///   caller key, so a retry of the same submission resolves the same reservation instead of
///   charging twice, and the commit is the acknowledgment point.
/// - The canonical hash covers the normalized request (sender, trimmed recipients, template id
///   and version, variables and optional expiry) and is independent of generated ids, route
///   selection and timestamps.
/// </summary>
public sealed class MessageIntakeService
{
    /// <summary>Upper bound for the derived quota reservation key.</summary>
    private const int MaxReservationKeyLength = IdempotencyRecord.MaxKeyLength;

    /// <summary>Problem-details type for an idempotency key reused with different content (HTTP 409).</summary>
    public const string IdempotencyConflictProblemType = "urn:mailer:problem:idempotency-conflict";

    /// <summary>
    /// Upper bound for an idempotency key per the HTTP transport contract (OpenAPI
    /// maxLength 128). The domain record accepts up to 255 internally, but the transport must
    /// reject an over-long key before any quota unit is consumed.
    /// </summary>
    private const int MaxIdempotencyKeyLength = 128;

    private static readonly Regex IdempotencyKeyPattern = new(
        "^[A-Za-z0-9._~:-]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string QuotaReservationPrefix = "intake:";

    private readonly ISenderIdentityLookup _senderLookup;
    private readonly IScopedSenderIdentityReader? _scopedSenderReader;
    private readonly IIntakeStore _store;
    private readonly IIntakeQuota _quota;
    private readonly ITemplateVersionReader _templates;
    private readonly IScopedTemplateVersionReader? _scopedTemplateReader;
    private readonly RenderSnapshotService _renderer;
    private readonly IntakeLimits _limits;
    private readonly RecipientValidationMode _recipientMode;
    private readonly IIntakeTransaction? _transaction;
    private readonly IIntakeRenderSnapshotWriter? _snapshotWriter;

    /// <summary>
    /// Creates the service. The renderer is the pinned-snapshot service so a commit or a retry
    /// cannot re-render against a newer template version.
    /// </summary>
    /// <exception cref="ArgumentNullException">Any dependency is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The recipient mode is not a defined posture.</exception>
    public MessageIntakeService(
        ISenderIdentityLookup senderLookup,
        IIntakeStore store,
        IIntakeQuota quota,
        ITemplateVersionReader templates,
        RenderSnapshotService renderer,
        IntakeLimits limits,
        RecipientValidationMode recipientMode = RecipientValidationMode.Remote,
        IIntakeTransaction? transaction = null)
        : this(senderLookup, store, quota, templates, renderer, limits, recipientMode, transaction, null)
    {
    }

    /// <summary>Creates intake with a scoped sender reader when the host has configured one.</summary>
    public MessageIntakeService(
        ISenderIdentityLookup senderLookup,
        IIntakeStore store,
        IIntakeQuota quota,
        ITemplateVersionReader templates,
        RenderSnapshotService renderer,
        IntakeLimits limits,
        RecipientValidationMode recipientMode,
        IIntakeTransaction? transaction,
        IScopedSenderIdentityReader? scopedSenderReader)
        : this(senderLookup, store, quota, templates, renderer, limits, recipientMode, transaction, scopedSenderReader, null)
    {
    }

    /// <summary>Creates intake with the host's scoped sender and template readers.</summary>
    public MessageIntakeService(
        ISenderIdentityLookup senderLookup,
        IIntakeStore store,
        IIntakeQuota quota,
        ITemplateVersionReader templates,
        RenderSnapshotService renderer,
        IntakeLimits limits,
        RecipientValidationMode recipientMode,
        IIntakeTransaction? transaction,
        IScopedSenderIdentityReader? scopedSenderReader,
        IScopedTemplateVersionReader? scopedTemplateReader)
        : this(senderLookup, store, quota, templates, renderer, limits, recipientMode, transaction, scopedSenderReader, scopedTemplateReader, null)
    {
    }

    /// <summary>Creates intake with the host's scoped readers and transactional render writer.</summary>
    public MessageIntakeService(
        ISenderIdentityLookup senderLookup,
        IIntakeStore store,
        IIntakeQuota quota,
        ITemplateVersionReader templates,
        RenderSnapshotService renderer,
        IntakeLimits limits,
        RecipientValidationMode recipientMode,
        IIntakeTransaction? transaction,
        IScopedSenderIdentityReader? scopedSenderReader,
        IScopedTemplateVersionReader? scopedTemplateReader,
        IIntakeRenderSnapshotWriter? snapshotWriter)
    {
        _senderLookup = senderLookup ?? throw new ArgumentNullException(nameof(senderLookup));
        _scopedSenderReader = scopedSenderReader;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _quota = quota ?? throw new ArgumentNullException(nameof(quota));
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _scopedTemplateReader = scopedTemplateReader;
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _recipientMode = recipientMode;
        _transaction = transaction;
        if (snapshotWriter is not null && transaction is null)
        {
            throw new ArgumentException("Protected render snapshots require an intake transaction.", nameof(transaction));
        }

        _snapshotWriter = snapshotWriter;
    }

    /// <summary>
    /// Canonical SHA-256 (64 lowercase hexadecimal characters) of a normalized intake request:
    /// sender id, trimmed recipients sorted ordinally, template id and version, ordinally sorted
    /// variables and the optional expiry. Generated ids, route selection, timestamps and the
    /// client correlation reference are excluded, so a logically identical request submitted with
    /// a different recipient order or a fresh message id hashes identically and is recognized as
    /// a duplicate rather than a new message.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">The request has no recipients or a null recipient entry.</exception>
    public static string ComputeCanonicalHash(MessageIntakeDto request) => CanonicalRequestHasher.Hash(request);

    /// <summary>
    /// Submits one intake request for the server-issued scope and acknowledges only after the
    /// atomic commit (message, recipients, one outbox dispatch per recipient and the idempotency
    /// record) completes. A replay with the same key and content returns the original message id;
    /// a replay with different content returns a 409 conflict carrying the stored message id and
    /// hash, never an acknowledgment.
    /// </summary>
    /// <param name="request">The validated intake request; must not be null.</param>
    /// <param name="scope">The server-issued request scope; must not be default.</param>
    /// <param name="idempotencyKey">The caller's opaque key, single token, at most 128 characters.</param>
    /// <param name="keyExpiresAt">The key retention expiry, strictly after <paramref name="now"/>.</param>
    /// <param name="now">The server clock used for expiry, the key window and quota.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The acknowledged submission or a typed rejection; never throws for a rejected request.</returns>
    public async Task<IntakeOutcome> SubmitAsync(
        MessageIntakeDto request,
        RequestScope scope,
        string idempotencyKey,
        DateTimeOffset keyExpiresAt,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);

        if (scope.Scope == default)
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "The request scope is missing a tenancy grant.");
        }

        if (request.Recipients is null || request.Recipients.Count == 0)
        {
            return Reject(IntakeFailureKind.EmptyRecipients, 400, QuotaPolicy.InvalidRequestProblemType,
                "At least one recipient is required.");
        }

        var requestedAddresses = new string[request.Recipients.Count];
        for (int index = 0; index < request.Recipients.Count; index++)
        {
            MessageRecipientDto? recipient = request.Recipients[index];
            if (recipient is null || string.IsNullOrWhiteSpace(recipient.Address))
            {
                return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                    "Every recipient entry must name a non-empty address.");
            }

            requestedAddresses[index] = recipient.Address;
        }

        // Sender authorization runs first: no render, reservation or commit for an unauthorized caller.
        SenderAuthorizationResult authorization = _scopedSenderReader is null
            ? SenderAuthorization.Authorize(request.SenderIdentityId, scope.Scope, _senderLookup)
            : await SenderAuthorization.AuthorizeScopedAsync(
                request.SenderIdentityId, scope.Scope, _scopedSenderReader, cancellationToken).ConfigureAwait(false);

        if (!authorization.IsAuthorized)
        {
            return authorization.Status switch
            {
                SenderAuthorizationStatus.UnknownSender or SenderAuthorizationStatus.UnverifiedSender
                    => Reject(IntakeFailureKind.UnauthenticatedSender, 401,
                        "urn:mailer:problem:unauthenticated", authorization.Reason),
                SenderAuthorizationStatus.ForeignSender
                    => Reject(IntakeFailureKind.ForbiddenSender, 403,
                        "urn:mailer:problem:forbidden-sender", authorization.Reason),
                _ => Reject(IntakeFailureKind.InvalidHeader, 400,
                    QuotaPolicy.InvalidRequestProblemType, authorization.Reason),
            };
        }

        RecipientValidationResult recipients = RecipientValidator.Validate(
            requestedAddresses,
            _recipientMode,
            _limits.MaxRecipients);

        if (!recipients.IsValid)
        {
            return MapRecipientFailure(recipients);
        }

        // The validated result carries the trimmed addresses; the canonical hash trims too, so
        // the stored content and the dedupe hash cannot diverge for padded input.
        string[] addresses = recipients.Recipients!.ToArray();

        // Idempotency-key contract (OpenAPI: 1..128 chars, single opaque token, no whitespace
        // or control characters) and retention are checked before any reservation so a 400
        // never consumes a quota unit; IntakeCommand.Create re-validates the same key later.
        IntakeOutcome? keyRejection = ValidateIdempotencyKey(idempotencyKey, now, keyExpiresAt);
        if (keyRejection is not null)
        {
            return keyRejection;
        }

        string canonicalJson = CanonicalRequestHasher.BuildCanonicalJson(request);
        int bodyBytes = Encoding.UTF8.GetByteCount(canonicalJson);

        TemplateVersion? version;
        TemplateVariableSchema? schema = null;
        if (_scopedTemplateReader is null)
        {
            version = await _templates.GetPublishedVersionAsync(request.TemplateId, request.TemplateVersion, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            (version, schema) = await _scopedTemplateReader
                .ReadPublishedAsync(scope.Scope, request.TemplateId, request.TemplateVersion, cancellationToken)
                .ConfigureAwait(false);
        }

        if (version is null || !version.Template.Scope.Equals(scope.Scope) ||
            !string.Equals(version.Template.TemplateId, request.TemplateId, StringComparison.Ordinal) ||
            version.Version != request.TemplateVersion)
        {
            return Reject(IntakeFailureKind.TemplateNotFound, 422,
                "urn:mailer:problem:template-not-found",
                $"Template '{request.TemplateId}' version {request.TemplateVersion} does not exist.");
        }

        if (!version.IsPublished)
        {
            return Reject(IntakeFailureKind.TemplateNotPublished, 422,
                "urn:mailer:problem:template-not-published",
                $"Template '{request.TemplateId}' version {request.TemplateVersion} is not published.");
        }

        if (_scopedTemplateReader is null)
        {
            schema = await _templates.GetSchemaAsync(request.TemplateId, request.TemplateVersion, cancellationToken)
                .ConfigureAwait(false);
        }

        if (schema is null)
        {
            return Reject(IntakeFailureKind.TemplateNotFound, 422,
                "urn:mailer:problem:template-not-found",
                $"Template '{request.TemplateId}' version {request.TemplateVersion} has no variable schema.");
        }

        RenderedContent rendered;
        try
        {
            rendered = _renderer.Render(
                version,
                schema,
                request.Variables ?? new Dictionary<string, string>(StringComparer.Ordinal));
        }
        catch (TemplateRenderException exception)
        {
            return Reject(IntakeFailureKind.TemplateRenderFailed, 422,
                "urn:mailer:problem:template-render-failed", exception.Message);
        }

        DateTimeOffset requestedExpiry = request.ExpiresAt ?? now.Add(_limits.DefaultExpiry);
        int compiledBodyBytes = CompiledBodyBytes(rendered);

        // First policy pass with a synthetic granted reservation: limits and expiry are checked
        // before anything is reserved, so a rejected request never consumes quota.
        IntakePolicyDecision preCheck = QuotaPolicy.Evaluate(
            _limits,
            addresses.Length,
            bodyBytes,
            compiledBodyBytes,
            now,
            requestedExpiry,
            GrantedReservation(addresses.Length));

        if (!preCheck.IsAccepted)
        {
            return MapPolicyFailure(preCheck);
        }

        string? reservationKey = BuildReservationKey(scope.Scope, idempotencyKey);
        if (reservationKey is null)
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "The idempotency key is too long to derive a scoped reservation key.");
        }

        if (authorization.Sender is not { } sender)
        {
            return Reject(IntakeFailureKind.UnauthenticatedSender, 401,
                "urn:mailer:problem:unauthenticated", "The authorized sender is missing.");
        }

        IntakeCommand command;
        try
        {
            var message = Message.Create(
                scope.Scope,
                sender,
                request.TemplateId,
                request.TemplateVersion,
                request.Variables,
                CreateRecipients(addresses, now),
                preCheck.ResolvedExpiry ?? requestedExpiry,
                now);
            command = IntakeCommand.Create(message, idempotencyKey, keyExpiresAt, now) with
            {
                VerifiedSenderIdentityId = _scopedSenderReader is null ? null : request.SenderIdentityId?.Trim()
            };
        }
        catch (ArgumentException exception)
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400,
                QuotaPolicy.InvalidRequestProblemType, exception.Message);
        }

        if (_transaction is null)
        {
            var failure = await ReserveQuotaAsync(command, reservationKey, bodyBytes, compiledBodyBytes,
                chargeNewGeneration: false, cancellationToken).ConfigureAwait(false);
            return failure ?? await SubmitCommandAsync(command, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            return await _transaction.ExecuteAsync(
                async ct =>
                {
                    // Stage intake before taking the quota counter lock. A quota rejection rolls
                    // the staged writes back, and a replay must not reserve outside a rolled-back transaction.
                    var outcome = await SubmitCommandAsync(command, ct).ConfigureAwait(false);
                    if (!outcome.IsAccepted || outcome.Decision == IntakeDecision.Duplicate)
                    {
                        return outcome;
                    }

                    if (_snapshotWriter is not null)
                    {
                        await _snapshotWriter.StoreAsync(outcome.MessageId, command.Message.Scope, rendered, ct)
                            .ConfigureAwait(false);
                    }

                    var failure = await ReserveQuotaAsync(command, reservationKey, bodyBytes, compiledBodyBytes,
                        chargeNewGeneration: true, ct).ConfigureAwait(false);
                    return failure ?? outcome;
                },
                outcome => outcome.IsAccepted,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Reject(IntakeFailureKind.CommitFailed, 503,
                "urn:mailer:problem:precommit-unavailable",
                "The intake commit did not complete; the request was not acknowledged.");
        }
    }

    private async Task<IntakeOutcome?> ReserveQuotaAsync(
        IntakeCommand command,
        string reservationKey,
        int bodyBytes,
        int compiledBodyBytes,
        bool chargeNewGeneration,
        CancellationToken cancellationToken)
    {
        var message = command.Message;
        int units = message.Recipients.Count;
        QuotaReservationResult reservation;
        try
        {
            reservation = await _quota
                .ReserveAsync(message.Scope, reservationKey, units, command.Now, cancellationToken)
                .ConfigureAwait(false);
            if (chargeNewGeneration && reservation.IsDuplicate)
            {
                // An expired intake key can name a new message while its old reservation remains.
                // Keep the scoped key for the first generation so older callers still deduplicate.
                reservation = await _quota
                    .ReserveAsync(message.Scope, $"{QuotaReservationPrefix}message:{message.Id:N}", units,
                        command.Now, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Reject(IntakeFailureKind.CommitFailed, 503,
                "urn:mailer:problem:quota-unavailable",
                "The quota reservation could not be completed.");
        }

        IntakePolicyDecision decision = QuotaPolicy.Evaluate(
            _limits,
            units,
            bodyBytes,
            compiledBodyBytes,
            command.Now,
            message.ExpiresAt,
            reservation);
        return decision.IsAccepted ? null : MapPolicyFailure(decision);
    }

    private async Task<IntakeOutcome> SubmitCommandAsync(IntakeCommand command, CancellationToken cancellationToken)
    {
        IntakeResult result;
        try
        {
            // With a coordinator, the caller waits for its enclosing commit before acknowledging.
            result = await _store.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Reject(IntakeFailureKind.CommitFailed, 503,
                "urn:mailer:problem:precommit-unavailable",
                "The intake commit did not complete; the request was not acknowledged.");
        }

        if (result.IsConflict)
        {
            // A replay with different content is a client conflict, not an acknowledgment:
            // the commit created no new message and the transport must surface 409.
            return new IntakeOutcome(
                result.Decision,
                result.MessageId,
                result.ContentHash,
                result.ObservedAt,
                new IntakeFailure(
                    IntakeFailureKind.IdempotencyConflict,
                    409,
                    IdempotencyConflictProblemType,
                    $"The idempotency key was reused with a different canonical payload; no new message was created. Stored content hash: {result.ContentHash}"));
        }

        return new IntakeOutcome(
            result.Decision,
            result.MessageId,
            result.ContentHash,
            result.ObservedAt,
            Failure: null);
    }

    private int CompiledBodyBytes(RenderedContent rendered)
    {
        long bytes = rendered.PlainByteLength;
        if (_snapshotWriter is not null)
        {
            bytes += rendered.HtmlByteLength;
        }

        return (int)Math.Min(bytes, int.MaxValue);
    }

    private static QuotaReservationResult GrantedReservation(int units) => new(
        Guid.Empty,
        string.Empty,
        units,
        0,
        int.MaxValue,
        QuotaReservationDecision.Granted);

    private static IntakeOutcome? ValidateIdempotencyKey(
        string? idempotencyKey,
        DateTimeOffset now,
        DateTimeOffset keyExpiresAt)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "An idempotency key is required.");
        }

        if (idempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                $"An idempotency key must not exceed {MaxIdempotencyKeyLength} characters.");
        }

        if (idempotencyKey != idempotencyKey.Trim())
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "An idempotency key must not have leading or trailing whitespace.");
        }

        foreach (char character in idempotencyKey)
        {
            if (char.IsControl(character) || char.IsWhiteSpace(character))
            {
                return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                    "An idempotency key must not contain whitespace or control characters.");
            }
        }

        if (!IdempotencyKeyPattern.IsMatch(idempotencyKey))
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "An idempotency key contains characters outside the allowed set [A-Za-z0-9._~:-].");
        }

        if (keyExpiresAt <= now)
        {
            return Reject(IntakeFailureKind.InvalidRequest, 400, QuotaPolicy.InvalidRequestProblemType,
                "The idempotency key expiry must be strictly after the submission time.");
        }

        return null;
    }

    private static string? BuildReservationKey(Scope scope, string idempotencyKey)
    {
        if (string.IsNullOrEmpty(idempotencyKey))
        {
            return null;
        }

        string key = $"{QuotaReservationPrefix}{scope.Tenant.Value}:{scope.App.Value}:{scope.Stream.Value}:{idempotencyKey}";
        return key.Length <= MaxReservationKeyLength ? key : null;
    }

    private static IReadOnlyList<Recipient> CreateRecipients(string[] addresses, DateTimeOffset createdAt) =>
        addresses.Select((address, index) => Recipient.Create(address, index, createdAt)).ToArray();

    private static IntakeOutcome Reject(IntakeFailureKind kind, int statusCode, string? problemType, string detail) =>
        Reject(kind, statusCode, problemType, detail, 0);

    private static IntakeOutcome Reject(
        IntakeFailureKind kind,
        int statusCode,
        string? problemType,
        string detail,
        int retryAfterSeconds) =>
        new(IntakeDecision.Conflict, Guid.Empty, string.Empty, default, new IntakeFailure(
            kind, statusCode, problemType, detail, retryAfterSeconds));

    private static IntakeOutcome MapRecipientFailure(RecipientValidationResult result) => result.Status switch
    {
        RecipientValidationStatus.EmptyRecipients => Reject(
            IntakeFailureKind.EmptyRecipients, 400, QuotaPolicy.InvalidRequestProblemType, result.Reason),
        RecipientValidationStatus.TooManyRecipients => Reject(
            IntakeFailureKind.RecipientLimitExceeded, 400,
            QuotaPolicy.RecipientLimitExceededProblemType, result.Reason),
        RecipientValidationStatus.HeaderInjection => Reject(
            IntakeFailureKind.RecipientInjection, 400, QuotaPolicy.InvalidRequestProblemType, result.Reason),
        RecipientValidationStatus.InvalidAddress => Reject(
            IntakeFailureKind.InvalidRecipient, 400, QuotaPolicy.InvalidRequestProblemType, result.Reason),
        _ => Reject(IntakeFailureKind.InvalidRecipient, 400, QuotaPolicy.InvalidRequestProblemType, result.Reason),
    };

    private static IntakeOutcome MapPolicyFailure(IntakePolicyDecision decision) => decision.Kind switch
    {
        IntakePolicyDecisionKind.QuotaExceeded => Reject(
            IntakeFailureKind.QuotaExceeded, 429, QuotaPolicy.RateLimitedProblemType,
            decision.Detail, decision.RetryAfterSeconds),
        IntakePolicyDecisionKind.QuotaReservationMismatch => Reject(
            IntakeFailureKind.QuotaReservationMismatch, 500,
            QuotaPolicy.QuotaReservationMismatchProblemType, decision.Detail),
        _ => Reject(decision.Kind switch
            {
                IntakePolicyDecisionKind.InvalidRequest => IntakeFailureKind.InvalidRequest,
                IntakePolicyDecisionKind.RecipientLimitExceeded => IntakeFailureKind.RecipientLimitExceeded,
                IntakePolicyDecisionKind.PayloadTooLarge => IntakeFailureKind.PayloadTooLarge,
                IntakePolicyDecisionKind.ComposedMessageTooLarge => IntakeFailureKind.ComposedMessageTooLarge,
                IntakePolicyDecisionKind.Expired => IntakeFailureKind.Expired,
                IntakePolicyDecisionKind.ExpiryTooLong => IntakeFailureKind.ExpiryTooLong,
                _ => IntakeFailureKind.Internal,
            }, decision.StatusCode, decision.ProblemType, decision.Detail, decision.RetryAfterSeconds),
    };
}
