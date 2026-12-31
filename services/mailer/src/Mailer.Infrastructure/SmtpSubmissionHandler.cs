using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using MimeKit;

namespace Mailer.Infrastructure;

/// <summary>
/// Resolves a presented secret to a stored <see cref="ApiCredential"/> without exposing raw keys
/// or lifecycle decisions to the lookup seam.
/// </summary>
public interface ISmtpCredentialLookup
{
    ApiCredential? FindByPresentedKey(string? presentedKey);
}

/// <summary>
/// Resolves a verified <see cref="SenderIdentity"/> owned by the authenticated <see cref="Scope"/>
/// for an SMTP envelope/header sender address.
/// </summary>
public interface ISmtpSenderAuthorizer
{
    bool TryResolveVerifiedSender(Scope scope, string senderAddress, out SenderIdentity sender);
}

/// <summary>
/// Reads confirmed <see cref="SuppressionRecord"/> entries applicable to a scope for pre-accept
/// suppression checks.
/// </summary>
public interface ISmtpSuppressionLookup
{
    IReadOnlyCollection<SuppressionRecord> GetSuppressions(Scope scope);
}

/// <summary>
/// Configuration for <see cref="SmtpSubmissionHandler"/>. Listeners remain opt-in and local-only;
/// this options record carries no production host or runtime registration wiring.
/// </summary>
public sealed record SmtpSubmissionOptions
{
    public string ServerDomain { get; init; } = "smtp.mailer.local";

    public X509Certificate2? ServerCertificate { get; init; }

    public bool RequireImplicitTls { get; init; }

    public IntakeLimits Limits { get; init; } = IntakeLimits.Default;

    public bool AllowInvalidDomainsOnly { get; init; } = true;

    public Func<Scope, bool>? IsScopeActive { get; init; }

    public Func<DateTimeOffset> UtcNow { get; init; } = static () => DateTimeOffset.UtcNow;
}

/// <summary>
/// Local private authenticated SMTP submission handler implementing the MLR-0192 contract:
/// mandatory TLS (implicit or STARTTLS with TLS 1.2/1.3), server-derived <see cref="RequestScope"/>
/// via <see cref="ApiCredentialVerifier"/>, verified sender authorization, relay abuse and
/// <c>.invalid</c>-only fixture guard, <see cref="IntakeLimits"/> / <see cref="QuotaPolicy"/>
/// enforcement, and atomic durable commit via <see cref="IIntakeTransaction"/> before returning
/// <c>250</c>.
/// </summary>
public sealed class SmtpSubmissionHandler
{
    private const int MaxCommandLineBytes = 2048;
    private const SslProtocols AllowedTlsProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    private readonly ISmtpCredentialLookup _credentialLookup;
    private readonly ISmtpSenderAuthorizer _senderAuthorizer;
    private readonly IIntakeStore _intakeStore;
    private readonly IIntakeQuota _intakeQuota;
    private readonly IIntakeTransaction? _intakeTransaction;
    private readonly ISmtpSuppressionLookup? _suppressionLookup;
    private readonly ApiCredentialVerifier _credentialVerifier = new();
    private readonly SmtpSubmissionOptions _options;

    public SmtpSubmissionHandler(
        ISmtpCredentialLookup credentialLookup,
        ISmtpSenderAuthorizer senderAuthorizer,
        IIntakeStore intakeStore,
        IIntakeQuota intakeQuota,
        IIntakeTransaction? intakeTransaction = null,
        ISmtpSuppressionLookup? suppressionLookup = null,
        SmtpSubmissionOptions? options = null)
    {
        _credentialLookup = credentialLookup ?? throw new ArgumentNullException(nameof(credentialLookup));
        _senderAuthorizer = senderAuthorizer ?? throw new ArgumentNullException(nameof(senderAuthorizer));
        _intakeStore = intakeStore ?? throw new ArgumentNullException(nameof(intakeStore));
        _intakeQuota = intakeQuota ?? throw new ArgumentNullException(nameof(intakeQuota));
        _intakeTransaction = intakeTransaction;
        _suppressionLookup = suppressionLookup;
        _options = options ?? new SmtpSubmissionOptions();
    }

    /// <summary>
    /// Runs one SMTP submission session over <paramref name="stream"/> until <c>QUIT</c>,
    /// disconnect, or cancellation.
    /// </summary>
    public async Task HandleSessionAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Stream activeStream = stream;
        SslStream? ownedSslStream = null;

        try
        {
            if (_options.RequireImplicitTls && !IsSecureTlsStream(activeStream))
            {
                if (_options.ServerCertificate is null)
                {
                    return;
                }

                ownedSslStream = await UpgradeToTlsAsync(activeStream, cancellationToken).ConfigureAwait(false);
                if (ownedSslStream is null)
                {
                    return;
                }

                activeStream = ownedSslStream;
            }

            var state = new SessionState
            {
                IsTls = IsSecureTlsStream(activeStream)
            };

            await WriteReplyAsync(activeStream, $"220 {_options.ServerDomain} ESMTP Mailer Private Submission", cancellationToken)
                .ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                LineReadResult lineResult = await ReadCommandLineAsync(activeStream, MaxCommandLineBytes, cancellationToken)
                    .ConfigureAwait(false);

                if (lineResult.IsEof)
                {
                    break;
                }

                if (lineResult.HasBareCrOrLf || lineResult.HasControlCharacters || lineResult.TooLong)
                {
                    await WriteReplyAsync(activeStream, "501 5.5.4 Invalid command syntax or control characters", cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                string line = lineResult.Line;
                if (string.IsNullOrWhiteSpace(line))
                {
                    await WriteReplyAsync(activeStream, "500 5.5.2 Unrecognized command", cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                (string verb, string argument) = SplitCommand(line);

                if (verb.Equals("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteReplyAsync(activeStream, "221 2.0.0 Bye", cancellationToken).ConfigureAwait(false);
                    break;
                }

                if (verb.Equals("NOOP", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteReplyAsync(activeStream, "250 2.0.0 Ok", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("RSET", StringComparison.OrdinalIgnoreCase))
                {
                    state.ResetEnvelope();
                    await WriteReplyAsync(activeStream, "250 2.0.0 Ok", cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("EHLO", StringComparison.OrdinalIgnoreCase) || verb.Equals("HELO", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(argument))
                    {
                        await WriteReplyAsync(activeStream, "501 5.5.4 Domain address required", cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    state.EhloSeen = true;
                    state.ResetEnvelope();

                    if (verb.Equals("EHLO", StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteEhloCapabilitiesAsync(activeStream, state.IsTls, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteReplyAsync(activeStream, $"250 {_options.ServerDomain} Hello", cancellationToken)
                            .ConfigureAwait(false);
                    }

                    continue;
                }

                if (verb.Equals("STARTTLS", StringComparison.OrdinalIgnoreCase))
                {
                    if (state.IsTls)
                    {
                        await WriteReplyAsync(activeStream, "503 5.5.1 TLS already active", cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    if (_options.ServerCertificate is null)
                    {
                        await WriteReplyAsync(activeStream, "454 4.7.0 TLS not available", cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    await WriteReplyAsync(activeStream, "220 2.0.0 Ready to start TLS", cancellationToken)
                        .ConfigureAwait(false);

                    ownedSslStream = await UpgradeToTlsAsync(activeStream, cancellationToken).ConfigureAwait(false);
                    if (ownedSslStream is null)
                    {
                        break;
                    }

                    activeStream = ownedSslStream;
                    state.ResetForTls();
                    continue;
                }

                if (!state.IsTls && (verb.Equals("AUTH", StringComparison.OrdinalIgnoreCase)
                    || verb.Equals("MAIL", StringComparison.OrdinalIgnoreCase)
                    || verb.Equals("RCPT", StringComparison.OrdinalIgnoreCase)
                    || verb.Equals("DATA", StringComparison.OrdinalIgnoreCase)))
                {
                    await WriteReplyAsync(activeStream, "530 5.7.0 Must issue a STARTTLS command first", cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("AUTH", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleAuthAsync(activeStream, argument, state, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("MAIL", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleMailFromAsync(activeStream, argument, state, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("RCPT", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleRcptToAsync(activeStream, argument, state, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (verb.Equals("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleDataAsync(activeStream, state, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await WriteReplyAsync(activeStream, "502 5.5.2 Command not implemented", cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (ownedSslStream is not null)
            {
                await ownedSslStream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task WriteEhloCapabilitiesAsync(Stream stream, bool isTls, CancellationToken cancellationToken)
    {
        var lines = new List<string>
        {
            $"250-{_options.ServerDomain} Hello"
        };

        if (isTls)
        {
            lines.Add("250-AUTH PLAIN LOGIN");
        }
        else
        {
            lines.Add("250-STARTTLS");
        }

        lines.Add($"250 SIZE {_options.Limits.MaxComposedMessageBytes}");

        foreach (string line in lines)
        {
            await WriteReplyAsync(stream, line, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleAuthAsync(
        Stream stream,
        string argument,
        SessionState state,
        CancellationToken cancellationToken)
    {
        if (!state.EhloSeen)
        {
            await WriteReplyAsync(stream, "503 5.5.1 Send EHLO first", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (state.AuthenticatedScope is not null)
        {
            await WriteReplyAsync(stream, "503 5.5.1 Already authenticated", cancellationToken).ConfigureAwait(false);
            return;
        }

        (string mechanism, string initialResponse) = SplitCommand(argument);
        string? presentedSecret;

        if (mechanism.Equals("PLAIN", StringComparison.OrdinalIgnoreCase))
        {
            string encoded = initialResponse;
            if (string.IsNullOrEmpty(encoded))
            {
                await WriteReplyAsync(stream, "334 ", cancellationToken).ConfigureAwait(false);
                LineReadResult response = await ReadCommandLineAsync(stream, MaxCommandLineBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (response.IsEof || response.HasBareCrOrLf || response.HasControlCharacters || response.TooLong)
                {
                    await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }

                encoded = response.Line.Trim();
            }

            if (!TryDecodeAuthPlain(encoded, out presentedSecret))
            {
                await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }
        else if (mechanism.Equals("LOGIN", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(initialResponse))
            {
                await WriteReplyAsync(stream, "334 VXNlcm5hbWU6", cancellationToken).ConfigureAwait(false);
                LineReadResult userLine = await ReadCommandLineAsync(stream, MaxCommandLineBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (userLine.IsEof || userLine.HasBareCrOrLf || userLine.HasControlCharacters || userLine.TooLong)
                {
                    await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                        .ConfigureAwait(false);
                    return;
                }
            }

            await WriteReplyAsync(stream, "334 UGFzc3dvcmQ6", cancellationToken).ConfigureAwait(false);
            LineReadResult passLine = await ReadCommandLineAsync(stream, MaxCommandLineBytes, cancellationToken)
                .ConfigureAwait(false);
            if (passLine.IsEof || passLine.HasBareCrOrLf || passLine.HasControlCharacters || passLine.TooLong
                || !TryDecodeBase64Utf8(passLine.Line.Trim(), out presentedSecret))
            {
                await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
        }
        else
        {
            await WriteReplyAsync(stream, "504 5.5.4 Unrecognized authentication type", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        ApiCredential? credential;
        try
        {
            credential = _credentialLookup.FindByPresentedKey(presentedSecret);
        }
        catch
        {
            await WriteReplyAsync(stream, "451 4.3.0 Temporary local error; try again later", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        ApiCredentialVerification verification = _credentialVerifier.Verify(credential, presentedSecret, _options.UtcNow());
        if (!verification.IsValid || verification.Scope is null)
        {
            await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        RequestScope requestScope = RequestScope.FromServerGrant(verification.Scope.Value);
        if (_options.IsScopeActive is not null && !_options.IsScopeActive(requestScope.Scope))
        {
            await WriteReplyAsync(stream, "535 5.7.8 Authentication credentials invalid", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        state.AuthenticatedScope = requestScope;
        await WriteReplyAsync(stream, "235 2.7.0 Authentication successful", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleMailFromAsync(
        Stream stream,
        string argument,
        SessionState state,
        CancellationToken cancellationToken)
    {
        if (state.AuthenticatedScope is null)
        {
            await WriteReplyAsync(stream, "530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (state.MailFrom is not null)
        {
            await WriteReplyAsync(stream, "503 5.5.1 Nested MAIL command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryParseReversePath(argument, out string? address, out bool isNullSender, out long? declaredSize))
        {
            await WriteReplyAsync(stream, "553 5.1.3 Invalid sender address", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (isNullSender)
        {
            await WriteReplyAsync(stream, "550 5.7.1 Null sender not permitted for submission", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (declaredSize.HasValue && declaredSize.Value > _options.Limits.MaxComposedMessageBytes)
        {
            await WriteReplyAsync(stream, "552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!TryNormalizeMailboxAddress(address!, out string normalizedSender, out _))
        {
            await WriteReplyAsync(stream, "553 5.1.3 Invalid sender address", cancellationToken).ConfigureAwait(false);
            return;
        }

        SenderIdentity resolvedSender;
        bool senderFound;
        try
        {
            senderFound = _senderAuthorizer.TryResolveVerifiedSender(
                state.AuthenticatedScope.Scope,
                normalizedSender,
                out resolvedSender);
        }
        catch
        {
            await WriteReplyAsync(stream, "451 4.3.0 Temporary local error; try again later", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!senderFound
            || resolvedSender.Verification != SenderVerificationStatus.Verified
            || !resolvedSender.Scope.Equals(state.AuthenticatedScope.Scope))
        {
            await WriteReplyAsync(stream, "550 5.7.1 Sender not authorized for authenticated scope", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        state.MailFrom = normalizedSender;
        state.AuthorizedSender = resolvedSender;
        state.Recipients.Clear();
        await WriteReplyAsync(stream, "250 2.1.0 Ok", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleRcptToAsync(
        Stream stream,
        string argument,
        SessionState state,
        CancellationToken cancellationToken)
    {
        if (state.AuthenticatedScope is null)
        {
            await WriteReplyAsync(stream, "530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (state.MailFrom is null)
        {
            await WriteReplyAsync(stream, "503 5.5.1 Need MAIL command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryParseForwardPath(argument, out string? rawAddress)
            || !TryNormalizeMailboxAddress(rawAddress!, out string normalizedRecipient, out string domain))
        {
            await WriteReplyAsync(stream, "553 5.1.3 Invalid recipient address", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_options.AllowInvalidDomainsOnly && !IsInvalidFixtureDomain(domain))
        {
            await WriteReplyAsync(stream, "550 5.7.1 Local fixture accepts .invalid domains only", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (state.Recipients.Count >= _options.Limits.MaxRecipients)
        {
            await WriteReplyAsync(stream, "452 4.5.3 Too many recipients", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_suppressionLookup is not null)
        {
            IReadOnlyCollection<SuppressionRecord> suppressions;
            try
            {
                suppressions = _suppressionLookup.GetSuppressions(state.AuthenticatedScope.Scope);
            }
            catch
            {
                await WriteReplyAsync(stream, "451 4.3.0 Temporary local error; try again later", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            SuppressionPolicyDecision decision = SuppressionPolicy.Evaluate(
                state.AuthenticatedScope.Scope,
                normalizedRecipient,
                suppressions);

            if (decision.IsBlocked)
            {
                await WriteReplyAsync(stream, "550 5.7.1 Recipient suppressed", cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        state.Recipients.Add(normalizedRecipient);
        await WriteReplyAsync(stream, "250 2.1.5 Ok", cancellationToken).ConfigureAwait(false);
    }

    private async Task HandleDataAsync(
        Stream stream,
        SessionState state,
        CancellationToken cancellationToken)
    {
        if (state.AuthenticatedScope is null)
        {
            await WriteReplyAsync(stream, "530 5.7.0 Authentication required", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (state.MailFrom is null || state.AuthorizedSender is null || state.Recipients.Count == 0)
        {
            await WriteReplyAsync(stream, "503 5.5.1 No valid recipients", cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteReplyAsync(stream, "354 End data with <CR><LF>.<CR><LF>", cancellationToken).ConfigureAwait(false);

        DataReadResult dataResult = await ReadDataPayloadAsync(
            stream,
            _options.Limits.MaxComposedMessageBytes,
            cancellationToken).ConfigureAwait(false);

        if (dataResult.IsEof)
        {
            return;
        }

        if (dataResult.ExceededSizeLimit)
        {
            state.ResetEnvelope();
            await WriteReplyAsync(stream, "552 5.3.4 Message size exceeds fixed maximum message size", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (dataResult.HasBareCrOrLf)
        {
            state.ResetEnvelope();
            await WriteReplyAsync(stream, "550 5.6.0 Bare CR or LF not permitted in DATA", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (!TryBuildDurableCommand(
            state.AuthenticatedScope.Scope,
            state.AuthorizedSender.Value,
            state.MailFrom,
            state.Recipients,
            dataResult.PayloadBytes,
            out IntakeCommand? command,
            out int composedBytes,
            out string? rejectionReply))
        {
            state.ResetEnvelope();
            await WriteReplyAsync(stream, rejectionReply!, cancellationToken).ConfigureAwait(false);
            return;
        }

        string reply = await CommitIntakeAsync(
            state.AuthenticatedScope.Scope,
            state.Recipients.Count,
            composedBytes,
            command!,
            cancellationToken).ConfigureAwait(false);

        state.ResetEnvelope();
        await WriteReplyAsync(stream, reply, cancellationToken).ConfigureAwait(false);
    }

    private bool TryBuildDurableCommand(
        Scope scope,
        SenderIdentity sender,
        string mailFrom,
        IReadOnlyList<string> recipients,
        byte[] rawMimeBytes,
        out IntakeCommand? command,
        out int composedBytes,
        out string? rejectionReply)
    {
        command = null;
        composedBytes = rawMimeBytes.Length;
        rejectionReply = null;

        MimeMessage mime;
        try
        {
            using var ms = new MemoryStream(rawMimeBytes, writable: false);
            mime = MimeMessage.Load(ms);
        }
        catch
        {
            rejectionReply = "550 5.6.0 Missing or invalid required MIME headers";
            return false;
        }

        if (mime.From.Mailboxes.Count() != 1
            || string.IsNullOrWhiteSpace(mime.Subject)
            || !mime.Headers.Contains(HeaderId.Date)
            || string.IsNullOrWhiteSpace(mime.MessageId)
            || (!mime.To.Mailboxes.Any() && !mime.Cc.Mailboxes.Any()))
        {
            rejectionReply = "550 5.6.0 Missing or invalid required MIME headers";
            return false;
        }

        string mimeFrom = mime.From.Mailboxes.Single().Address.Trim();
        if (!string.Equals(mimeFrom, mailFrom, StringComparison.OrdinalIgnoreCase))
        {
            rejectionReply = "550 5.7.1 Sender not authorized for authenticated scope";
            return false;
        }

        mime.Bcc.Clear();

        byte[] canonicalBytes;
        using (var canonicalStream = new MemoryStream())
        {
            mime.WriteTo(canonicalStream);
            canonicalBytes = canonicalStream.ToArray();
        }

        composedBytes = canonicalBytes.Length;
        if (composedBytes > _options.Limits.MaxComposedMessageBytes)
        {
            rejectionReply = "552 5.3.4 Message size exceeds fixed maximum message size";
            return false;
        }

        DateTimeOffset now = _options.UtcNow();
        DateTimeOffset expiresAt = now + _options.Limits.DefaultExpiry;
        string canonicalMessageId = mime.MessageId.Trim();
        string mimeSha256 = Convert.ToHexString(SHA256.HashData(canonicalBytes)).ToLowerInvariant();
        string idempotencyKey = BuildIdempotencyKey(canonicalMessageId);

        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["message_id"] = canonicalMessageId,
            ["mime_sha256"] = mimeSha256,
            ["subject"] = mime.Subject.Length <= 256 ? mime.Subject : mime.Subject[..256]
        };

        var domainRecipients = recipients
            .Select((address, index) => Recipient.Create(address, index, now))
            .ToArray();

        Message message = Message.Create(
            scope,
            sender,
            "smtp-raw-mime",
            1,
            variables,
            domainRecipients,
            expiresAt,
            now);

        command = IntakeCommand.Create(message, idempotencyKey, expiresAt, now);
        return true;
    }

    private async Task<string> CommitIntakeAsync(
        Scope scope,
        int recipientCount,
        int composedBytes,
        IntakeCommand command,
        CancellationToken cancellationToken)
    {
        try
        {
            async Task<(IntakePolicyDecision Policy, IntakeResult? Result)> ExecuteCoreAsync(CancellationToken ct)
            {
                string reservationKey = $"smtp-quota:{command.IdempotencyKey}";
                QuotaReservationResult quota = await _intakeQuota.ReserveAsync(
                    scope,
                    reservationKey,
                    recipientCount,
                    command.Now,
                    ct).ConfigureAwait(false);

                int boundedBodyBytes = Math.Min(composedBytes, _options.Limits.MaxBodyBytes);
                IntakePolicyDecision policy = QuotaPolicy.Evaluate(
                    _options.Limits,
                    recipientCount,
                    boundedBodyBytes,
                    composedBytes,
                    command.Now,
                    command.Message.ExpiresAt,
                    quota);

                if (!policy.IsAccepted)
                {
                    return (policy, null);
                }

                IntakeResult result = await _intakeStore.SubmitAsync(command, ct).ConfigureAwait(false);
                return (policy, result);
            }

            (IntakePolicyDecision Policy, IntakeResult? Result) outcome;
            if (_intakeTransaction is not null)
            {
                outcome = await _intakeTransaction.ExecuteAsync(
                    ExecuteCoreAsync,
                    static result => result.Policy.IsAccepted
                        && result.Result is not null
                        && (result.Result.IsNew || result.Result.IsDuplicate),
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                outcome = await ExecuteCoreAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!outcome.Policy.IsAccepted)
            {
                return outcome.Policy.Kind == IntakePolicyDecisionKind.QuotaExceeded
                    ? $"452 4.7.1 Quota exceeded; retry after {_options.Limits.QuotaRetryAfterSeconds}s"
                    : "451 4.3.0 Temporary local error; try again later";
            }

            if (outcome.Result is null)
            {
                return "451 4.3.0 Temporary local error; try again later";
            }

            if (outcome.Result.IsConflict)
            {
                return "550 5.7.1 Idempotency conflict";
            }

            return $"250 2.0.0 Ok: queued as {outcome.Result.MessageId:D}";
        }
        catch
        {
            return "451 4.3.0 Temporary local error; try again later";
        }
    }

    private async Task<SslStream?> UpgradeToTlsAsync(Stream innerStream, CancellationToken cancellationToken)
    {
        if (_options.ServerCertificate is null)
        {
            return null;
        }

        var sslStream = new SslStream(innerStream, leaveInnerStreamOpen: true);
        try
        {
            var serverOptions = new SslServerAuthenticationOptions
            {
                ServerCertificate = _options.ServerCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = AllowedTlsProtocols,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };

            await sslStream.AuthenticateAsServerAsync(serverOptions, cancellationToken).ConfigureAwait(false);
            if (!IsSecureTlsStream(sslStream))
            {
                await sslStream.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            return sslStream;
        }
        catch
        {
            await sslStream.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private static bool IsSecureTlsStream(Stream stream) =>
        stream is SslStream { IsAuthenticated: true, SslProtocol: SslProtocols.Tls12 or SslProtocols.Tls13 };

    private static string BuildIdempotencyKey(string canonicalMessageId)
    {
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonicalMessageId));
        return "smtp:" + Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static bool TryDecodeAuthPlain(string base64, out string? secret)
    {
        secret = null;
        if (!TryDecodeBase64Bytes(base64, out byte[] raw))
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(raw);
        string[] parts = text.Split('\0');
        if (parts.Length != 3 || string.IsNullOrEmpty(parts[2]))
        {
            return false;
        }

        secret = parts[2];
        return true;
    }

    private static bool TryDecodeBase64Utf8(string base64, out string? decoded)
    {
        decoded = null;
        if (!TryDecodeBase64Bytes(base64, out byte[] raw))
        {
            return false;
        }

        decoded = Encoding.UTF8.GetString(raw);
        return !string.IsNullOrEmpty(decoded);
    }

    private static bool TryDecodeBase64Bytes(string base64, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        try
        {
            bytes = Convert.FromBase64String(base64);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool TryParseReversePath(
        string argument,
        out string? address,
        out bool isNullSender,
        out long? declaredSize)
    {
        address = null;
        isNullSender = false;
        declaredSize = null;

        if (!argument.StartsWith("FROM:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = argument[5..].Trim();
        if (!TryExtractBracketedAddress(rest, out string? inner, out string trailing))
        {
            return false;
        }

        if (inner!.Length == 0)
        {
            isNullSender = true;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(trailing))
        {
            string[] tokens = trailing.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string token in tokens)
            {
                if (token.StartsWith("SIZE=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!long.TryParse(token[5..], NumberStyles.None, CultureInfo.InvariantCulture, out long sizeVal))
                    {
                        return false;
                    }

                    declaredSize = sizeVal;
                }
            }
        }

        address = inner;
        return true;
    }

    private static bool TryParseForwardPath(string argument, out string? address)
    {
        address = null;
        if (!argument.StartsWith("TO:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = argument[3..].Trim();
        if (!TryExtractBracketedAddress(rest, out string? inner, out _) || string.IsNullOrEmpty(inner))
        {
            return false;
        }

        address = inner;
        return true;
    }

    private static bool TryExtractBracketedAddress(string input, out string? inner, out string trailing)
    {
        inner = null;
        trailing = string.Empty;

        if (!input.StartsWith('<'))
        {
            return false;
        }

        int closeIndex = input.IndexOf('>');
        if (closeIndex < 1)
        {
            return false;
        }

        inner = input[1..closeIndex];
        trailing = input[(closeIndex + 1)..].Trim();
        return true;
    }

    private static bool TryNormalizeMailboxAddress(string raw, out string normalized, out string domain)
    {
        normalized = string.Empty;
        domain = string.Empty;

        if (string.IsNullOrWhiteSpace(raw) || raw.Length > Recipient.MaxAddressLength)
        {
            return false;
        }

        // Reject source-routing (@a,@b:user@c) and percent-hack (user%target@relay).
        if (raw.StartsWith('@') || raw.Contains(':', StringComparison.Ordinal) || raw.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (char ch in raw)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
            {
                return false;
            }
        }

        int atIndex = raw.IndexOf('@');
        if (atIndex <= 0 || atIndex != raw.LastIndexOf('@') || atIndex == raw.Length - 1)
        {
            return false;
        }

        string localPart = raw[..atIndex];
        domain = raw[(atIndex + 1)..];

        if (localPart.StartsWith('.') || localPart.EndsWith('.') || localPart.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (domain.StartsWith('.') || domain.EndsWith('.') || domain.Contains("..", StringComparison.Ordinal) || !domain.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        normalized = raw.Trim();
        return true;
    }

    private static bool IsInvalidFixtureDomain(string domain) =>
        domain.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) && domain.Length > ".invalid".Length;

    private static (string Verb, string Argument) SplitCommand(string line)
    {
        int space = line.IndexOf(' ');
        if (space < 0)
        {
            return (line.Trim(), string.Empty);
        }

        return (line[..space].Trim(), line[(space + 1)..].Trim());
    }

    private static async Task WriteReplyAsync(Stream stream, string line, CancellationToken cancellationToken)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(line + "\r\n");
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LineReadResult> ReadCommandLineAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(128);
        byte[] single = new byte[1];
        bool sawCr = false;
        bool hasBareCrOrLf = false;
        bool hasControl = false;
        bool tooLong = false;

        while (true)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (buffer.Count == 0 && !sawCr)
                {
                    return LineReadResult.Eof();
                }

                return new LineReadResult(false, Encoding.UTF8.GetString(buffer.ToArray()), true, hasControl, tooLong);
            }

            byte b = single[0];
            if (b == (byte)'\n')
            {
                if (!sawCr)
                {
                    hasBareCrOrLf = true;
                }

                return new LineReadResult(false, Encoding.UTF8.GetString(buffer.ToArray()), hasBareCrOrLf, hasControl, tooLong);
            }

            if (sawCr)
            {
                hasBareCrOrLf = true;
                sawCr = false;
            }

            if (b == (byte)'\r')
            {
                sawCr = true;
                continue;
            }

            if (b < 0x20 || b == 0x7F)
            {
                hasControl = true;
            }

            if (buffer.Count < maxBytes)
            {
                buffer.Add(b);
            }
            else
            {
                tooLong = true;
            }
        }
    }

    private static async Task<DataReadResult> ReadDataPayloadAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();
        var lineBuffer = new List<byte>(256);
        byte[] single = new byte[1];
        bool sawCr = false;
        bool hasBareCrOrLf = false;
        bool exceeded = false;

        while (true)
        {
            int read = await stream.ReadAsync(single.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new DataReadResult(true, Array.Empty<byte>(), hasBareCrOrLf, exceeded);
            }

            byte b = single[0];
            if (b == (byte)'\n')
            {
                if (!sawCr)
                {
                    hasBareCrOrLf = true;
                }

                sawCr = false;

                if (lineBuffer.Count == 1 && lineBuffer[0] == (byte)'.')
                {
                    return new DataReadResult(false, payload.ToArray(), hasBareCrOrLf, exceeded);
                }

                int startOffset = lineBuffer.Count > 1 && lineBuffer[0] == (byte)'.' ? 1 : 0;
                int linePayloadLength = lineBuffer.Count - startOffset + 2;

                if (!exceeded)
                {
                    if (payload.Length + linePayloadLength > maxBytes)
                    {
                        exceeded = true;
                    }
                    else
                    {
                        if (lineBuffer.Count > startOffset)
                        {
                            payload.Write(lineBuffer.ToArray(), startOffset, lineBuffer.Count - startOffset);
                        }

                        payload.WriteByte((byte)'\r');
                        payload.WriteByte((byte)'\n');
                    }
                }

                lineBuffer.Clear();
                continue;
            }

            if (sawCr)
            {
                hasBareCrOrLf = true;
                sawCr = false;
            }

            if (b == (byte)'\r')
            {
                sawCr = true;
                continue;
            }

            if (!exceeded && lineBuffer.Count < maxBytes + 16)
            {
                lineBuffer.Add(b);
            }
            else
            {
                exceeded = true;
            }
        }
    }

    private sealed class SessionState
    {
        public bool IsTls { get; set; }

        public bool EhloSeen { get; set; }

        public RequestScope? AuthenticatedScope { get; set; }

        public string? MailFrom { get; set; }

        public SenderIdentity? AuthorizedSender { get; set; }

        public List<string> Recipients { get; } = new();

        public void ResetEnvelope()
        {
            MailFrom = null;
            AuthorizedSender = null;
            Recipients.Clear();
        }

        public void ResetForTls()
        {
            IsTls = true;
            EhloSeen = false;
            AuthenticatedScope = null;
            ResetEnvelope();
        }
    }

    private readonly record struct LineReadResult(
        bool IsEof,
        string Line,
        bool HasBareCrOrLf,
        bool HasControlCharacters,
        bool TooLong)
    {
        public static LineReadResult Eof() => new(true, string.Empty, false, false, false);
    }

    private readonly record struct DataReadResult(
        bool IsEof,
        byte[] PayloadBytes,
        bool HasBareCrOrLf,
        bool ExceededSizeLimit);
}

/// <summary>
/// Opt-in loopback-only (<c>127.0.0.1:0</c>) SMTP listener for local test verification. Never
/// binds to public interfaces and is never registered in host DI.
/// </summary>
public sealed class LoopbackSmtpListener : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly SmtpSubmissionHandler _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private bool _disposed;

    public LoopbackSmtpListener(SmtpSubmissionHandler handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public IPAddress BindAddress => ((IPEndPoint)_listener.LocalEndpoint).Address;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(async () =>
            {
                using (client)
                await using (NetworkStream stream = client.GetStream())
                {
                    await _handler.HandleSessionAsync(stream, cancellationToken).ConfigureAwait(false);
                }
            }, cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _listener.Stop();

        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException)
        {
        }

        _cts.Dispose();
    }
}
