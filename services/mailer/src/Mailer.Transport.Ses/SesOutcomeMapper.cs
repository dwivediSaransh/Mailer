using System;
using System.Net;
using Amazon.Runtime;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;

namespace Mailer.Transport.Ses;

/// <summary>
/// When the observed failure can be related to the request handoff. Timing only changes the
/// classification of ambiguous failures: a provider response that definitively rejects the
/// submission is still definite, while a timeout or unclassified transport failure after a
/// possible handoff is Unknown and must not be retried blindly.
/// </summary>
public enum SesRequestTiming
{
    /// <summary>The request was not sent, so a failure is proven preacceptance.</summary>
    BeforeSend = 0,

    /// <summary>The request may have reached SES, so an ambiguous failure must not be retried.</summary>
    AfterPossibleSend = 1,
}

/// <summary>
/// Classifies the outcome of one SES v2 submission into the neutral <see cref="SubmissionOutcome"/>
/// set. This mapper performs no I/O and never inspects provider message text: modeled exception
/// types and HTTP status codes decide the class, and an unclassified or ambiguous result is
/// Unknown. Only a successful response with a message id is accepted, and that message id is the
/// opaque transport receipt. Diagnostic text is bounded and never echoes provider content.
/// </summary>
public static class SesOutcomeMapper
{
    /// <summary>Phase evidence for an accepted handoff.</summary>
    public const string AcceptedPhaseEvidence = "accepted";

    /// <summary>Phase evidence for a rejection SES definitely returned.</summary>
    public const string ProviderRejectionPhaseEvidence = "provider rejection; not accepted";

    /// <summary>
    /// Phase evidence used when the request may have reached SES and no definite provider
    /// acceptance or rejection is available.
    /// </summary>
    public const string PossibleHandoffPhaseEvidence = "possible handoff; no accepted provider response";

    /// <summary>Classifies a successful SES response. A message id is required to accept.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="response"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="transportInstanceId"/> is blank. A non-200 status or a missing message id
    /// is returned as <see cref="SubmissionOutcome.Unknown"/> instead of throwing.
    /// </exception>
    public static SubmissionResult MapSendResponse(
        SendEmailResponse response,
        string transportInstanceId)
    {
        ArgumentNullException.ThrowIfNull(response);
        RequireTransportInstanceId(transportInstanceId);

        if (response.HttpStatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.MessageId))
        {
            return Unknown(
                transportInstanceId,
                "successful-shaped response without HTTP 200 and a message id is not an acceptance");
        }

        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = transportInstanceId,
            TransportReceiptId = response.MessageId,
            PhaseEvidence = AcceptedPhaseEvidence,
        };
    }

    /// <summary>
    /// Classifies an AWS SDK/SES service exception. Modeled types and HTTP statuses decide the
    /// class; a timeout-shaped or otherwise unclassified failure is Unknown after a possible
    /// handoff and transient only when it is a proven pre-send timeout.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="transportInstanceId"/> is blank.
    /// </exception>
    public static SubmissionResult MapException(
        AmazonServiceException exception,
        string transportInstanceId,
        SesRequestTiming timing = SesRequestTiming.BeforeSend)
    {
        ArgumentNullException.ThrowIfNull(exception);
        RequireTransportInstanceId(transportInstanceId);

        // SES answered, so these outcomes are definite even after a possible handoff.
        switch (exception)
        {
            case LimitExceededException:
            case TooManyRequestsException:
            case ConcurrentModificationException:
            case ConflictException:
            case InternalServiceErrorException:
                return Transient(transportInstanceId, ProviderRejectionPhaseEvidence);

            case BadRequestException:
            case DnsSetupNotSupportedException:
            case MailFromDomainNotVerifiedException:
            case MessageRejectedException:
            case NotFoundException:
                return Permanent(transportInstanceId, ProviderRejectionPhaseEvidence);

            case SendingPausedException:
            case AccountSuspendedException:
                return PolicyBlocked(transportInstanceId, ProviderRejectionPhaseEvidence);
        }

        switch ((int)exception.StatusCode)
        {
            case 429:
            case 500:
            case 502:
            case 503:
                return Transient(transportInstanceId, ProviderRejectionPhaseEvidence);

            case 400:
            case 404:
            case 410:
                return Permanent(transportInstanceId, ProviderRejectionPhaseEvidence);

            case 403:
                return PolicyBlocked(transportInstanceId, ProviderRejectionPhaseEvidence);

            case 408:
            case 504:
                return timing == SesRequestTiming.AfterPossibleSend
                    ? Unknown(transportInstanceId, PossibleHandoffPhaseEvidence + "; provider timeout")
                    : Transient(transportInstanceId, ProviderRejectionPhaseEvidence);
        }

        if (IsTimeoutException(exception))
        {
            return timing == SesRequestTiming.AfterPossibleSend
                ? Unknown(transportInstanceId, PossibleHandoffPhaseEvidence + "; timeout after possible handoff")
                : Transient(transportInstanceId, "pre-send timeout");
        }

        return Unknown(transportInstanceId, "unclassified SES service failure");
    }

    /// <summary>
    /// Classifies a transport failure that is not an SES service exception (for example a socket
    /// or cancellation failure). Only a timeout or cancellation before the send is a proven
    /// preacceptance transient; anything else, and every failure after a possible handoff, is
    /// Unknown so it can be reconciled instead of retried blindly.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="transportInstanceId"/> is blank.
    /// </exception>
    public static SubmissionResult MapTransportFailure(
        Exception failure,
        string transportInstanceId,
        SesRequestTiming timing = SesRequestTiming.BeforeSend)
    {
        ArgumentNullException.ThrowIfNull(failure);
        RequireTransportInstanceId(transportInstanceId);

        if (IsTimeoutException(failure))
        {
            return timing == SesRequestTiming.AfterPossibleSend
                ? Unknown(transportInstanceId, PossibleHandoffPhaseEvidence + "; timeout after possible handoff")
                : Transient(transportInstanceId, "pre-send timeout");
        }

        return Unknown(transportInstanceId, "unclassified transport failure");
    }

    /// <summary>
    /// Creates an Unknown result for a provider outcome the mapper cannot prove. Unknown never
    /// claims a receipt or a retry delay and is the fail-closed default.
    /// </summary>
    public static SubmissionResult MapUnknown(
        string transportInstanceId,
        string? phaseEvidence = null)
    {
        RequireTransportInstanceId(transportInstanceId);

        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.Unknown,
            TransportInstanceId = transportInstanceId,
            ProviderDiagnostic = "SES outcome could not be classified",
            PhaseEvidence = string.IsNullOrWhiteSpace(phaseEvidence)
                ? "unknown provider outcome"
                : phaseEvidence,
        };
    }

    private static SubmissionResult Transient(string transportInstanceId, string phaseEvidence)
    {
        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.NotAcceptedTransient,
            TransportInstanceId = transportInstanceId,
            PhaseEvidence = phaseEvidence,
        };
    }

    private static SubmissionResult Permanent(string transportInstanceId, string phaseEvidence)
    {
        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.NotAcceptedPermanent,
            TransportInstanceId = transportInstanceId,
            PhaseEvidence = phaseEvidence,
        };
    }

    private static SubmissionResult PolicyBlocked(string transportInstanceId, string phaseEvidence)
    {
        return new SubmissionResult
        {
            Outcome = SubmissionOutcome.PolicyBlocked,
            TransportInstanceId = transportInstanceId,
            PhaseEvidence = phaseEvidence,
        };
    }

    private static SubmissionResult Unknown(string transportInstanceId, string phaseEvidence)
    {
        return MapUnknown(transportInstanceId, phaseEvidence);
    }

    private static void RequireTransportInstanceId(string transportInstanceId)
    {
        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException(
                "TransportInstanceId is required.",
                nameof(transportInstanceId));
        }
    }

    private static bool IsTimeoutException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is OperationCanceledException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }
}