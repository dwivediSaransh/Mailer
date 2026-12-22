using System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Ports;

namespace Mailer.Transport.Ses;

/// <summary>
/// SES v2 email transport: the provider-neutral <see cref="IEmailTransport"/> over the
/// single-submission <see cref="ISesSubmitClient"/> seam.
///
/// The transport owns exactly one submission per call. It never loops, never retries and never
/// re-submits after a possible handoff: the seam (and, for the real adapter, the SDK
/// configuration with <c>MaxErrorRetry = 0</c>) is the only submission path, so an ambiguous
/// network error stays Unknown and is resolved through reconciliation rather than a blind resend.
/// Every diagnostic crossing the port boundary is redacted and bounded; credentials, bearer
/// tokens, AWS key ids and provider text never enter a result.
///
/// Construction takes the injected seam, so local/test runtimes never build a real SES client.
/// </summary>
public sealed class SesEmailTransport : IEmailTransport
{
    /// <summary>Default transport instance id echoed by the fixture seam; never a provider identifier.</summary>
    public const string DefaultTransportInstanceId = "ses_v2_transport";

    /// <summary>Phase evidence for a proven acceptance.</summary>
    public const string AcceptedPhaseEvidence = "ses accepted";

    /// <summary>Phase evidence when the seam rejected the submission or could not confirm it.</summary>
    public const string RejectedPhaseEvidence = "ses submit rejected or unconfirmed";

    /// <summary>Phase evidence when the seam failed outside its typed contract after a possible handoff.</summary>
    public const string UnexpectedPhaseEvidence = "possible handoff; no accepted provider response";

    /// <summary>AWS access key ids are provider identifiers and are never carried into a result.</summary>
    private static readonly Regex AccessKeyPattern = new(
        @"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ISesSubmitClient _submitClient;

    private readonly string _transportInstanceId;

    /// <summary>
    /// Creates the transport around an injected seam.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="submitClient"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="transportInstanceId"/> is blank.</exception>
    public SesEmailTransport(
        ISesSubmitClient submitClient,
        string transportInstanceId = DefaultTransportInstanceId)
    {
        _submitClient = submitClient ?? throw new ArgumentNullException(nameof(submitClient));
        _transportInstanceId = RequireTransportInstanceId(transportInstanceId);
    }

    /// <summary>The transport instance id every result and receipt attribution uses.</summary>
    public string TransportInstanceId => _transportInstanceId;

    /// <summary>
    /// Submits one pre-admitted recipient exactly once and maps the seam's typed receipt or
    /// failure into the neutral <see cref="SubmissionResult"/>. An invalid envelope is refused
    /// before any handoff; a seam failure is never retried by this transport.
    /// </summary>
    /// <exception cref="ArgumentException">The submission envelope is invalid.</exception>
    /// <exception cref="OperationCanceledException">The caller's token was already canceled or fired.</exception>
    public async Task<SubmissionResult> SubmitAsync(
        TransportSubmission request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransportSubmission.Invariants.Validate(request);

        SesSubmitReceipt receipt;
        try
        {
            receipt = await _submitClient.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (SesSubmitFailedException exception)
        {
            return MapFailure(exception.Result, RejectedPhaseEvidence);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Outside the seam's typed contract. This may still be a handoff, so it is Unknown,
            // never retried by this transport and never turned into a receipt.
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = _transportInstanceId,
                ProviderDiagnostic = TransportFactDiagnostics.Redact(
                    $"unexpected seam failure: {exception.GetType().Name}"),
                PhaseEvidence = UnexpectedPhaseEvidence,
            };
        }

        SesSubmitReceipt.Invariants.Validate(receipt);

        if (!string.Equals(receipt.TransportInstanceId, _transportInstanceId, StringComparison.Ordinal))
        {
            // A receipt issued under another identity must not be attributed to this transport.
            return new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = _transportInstanceId,
                ProviderDiagnostic = "seam receipt transport instance mismatch",
                PhaseEvidence = UnexpectedPhaseEvidence,
            };
        }

        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = _transportInstanceId,
            TransportReceiptId = receipt.ReceiptId,
            PhaseEvidence = AcceptedPhaseEvidence,
        };
    }

    private SubmissionResult MapFailure(SubmissionResult result, string phaseEvidence)
    {
        ArgumentNullException.ThrowIfNull(result);

        string? diagnostic = RedactSensitive(result.ProviderDiagnostic);

        var mapped = new SubmissionResult
        {
            Outcome = result.Outcome,
            TransportInstanceId = _transportInstanceId,
            TransportReceiptId = result.TransportReceiptId,
            ProviderDiagnostic = diagnostic,
            PhaseEvidence = phaseEvidence,
            RetryAfter = result.RetryAfter,
        };

        if (!string.Equals(result.TransportInstanceId, _transportInstanceId, StringComparison.Ordinal)
            || !IsValid(mapped))
        {
            // Fail closed: a result that cannot be stated under this transport is Unknown.
            mapped = new SubmissionResult
            {
                Outcome = SubmissionOutcome.Unknown,
                TransportInstanceId = _transportInstanceId,
                ProviderDiagnostic = diagnostic ?? "seam result could not be stated",
                PhaseEvidence = UnexpectedPhaseEvidence,
            };
        }

        return mapped;
    }

    private static string? RedactSensitive(string? rawDiagnostic)
    {
        string scrubbed = AccessKeyPattern.Replace(rawDiagnostic ?? string.Empty, "[redacted]");
        return TransportFactDiagnostics.Redact(scrubbed.Length == 0 ? null : scrubbed);
    }

    private static bool IsValid(SubmissionResult result)
    {
        try
        {
            SubmissionResult.Invariants.Validate(result);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string RequireTransportInstanceId(string transportInstanceId)
    {
        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        return transportInstanceId;
    }
}