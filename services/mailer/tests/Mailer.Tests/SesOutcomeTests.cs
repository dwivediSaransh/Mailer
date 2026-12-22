using System;
using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;
using Mailer.Transport.Ses;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for <see cref="SesOutcomeMapper"/>: 200 with a message id is accepted with an
/// opaque receipt; modeled throttle/permanent/policy outcomes and generic statuses classify by
/// type or status; timeouts and unclassified failures after a possible handoff are Unknown; and
/// provider message text never influences or leaks into the result. Local fixture only: no real
/// SES, DNS, credentials or network.
/// </summary>
public sealed class SesOutcomeTests
{
    private const string TransportInstanceId = "ses_local_fixture";

    private static readonly Type[] ThrottleTypes =
    [
        typeof(LimitExceededException),
        typeof(TooManyRequestsException),
        typeof(ConcurrentModificationException),
        typeof(ConflictException),
        typeof(InternalServiceErrorException),
    ];

    private static readonly Type[] PermanentTypes =
    [
        typeof(MessageRejectedException),
        typeof(BadRequestException),
        typeof(MailFromDomainNotVerifiedException),
        typeof(NotFoundException),
        typeof(DnsSetupNotSupportedException),
    ];

    private static readonly Type[] PolicyTypes =
    [
        typeof(SendingPausedException),
        typeof(AccountSuspendedException),
    ];

    [Fact]
    public void MapSendResponse_Accepts_200_With_MessageId_As_Opaque_Receipt()
    {
        var response = new SendEmailResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            MessageId = "ses-message-001",
        };

        SubmissionResult result = SesOutcomeMapper.MapSendResponse(response, TransportInstanceId);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal("ses-message-001", result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Null(result.ProviderDiagnostic);
        Assert.Equal(SesOutcomeMapper.AcceptedPhaseEvidence, result.PhaseEvidence);
        SubmissionResult.Invariants.Validate(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MapSendResponse_Without_MessageId_Is_Unknown_Not_Accepted(string? messageId)
    {
        var response = new SendEmailResponse
        {
            HttpStatusCode = HttpStatusCode.OK,
            MessageId = messageId!,
        };

        SubmissionResult result = SesOutcomeMapper.MapSendResponse(response, TransportInstanceId);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Contains("message id", result.PhaseEvidence, StringComparison.OrdinalIgnoreCase);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public void MapSendResponse_Non200_Is_Unknown_Even_With_A_MessageId()
    {
        var response = new SendEmailResponse
        {
            HttpStatusCode = HttpStatusCode.InternalServerError,
            MessageId = "ses-message-002",
        };

        SubmissionResult result = SesOutcomeMapper.MapSendResponse(response, TransportInstanceId);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public void MapException_Classifies_Modeled_Throttles_As_Transient_After_Possible_Handoff()
    {
        foreach (Type type in ThrottleTypes)
        {
            AmazonServiceException exception = Modeled(
                type,
                "throttled",
                HttpStatusCode.InternalServerError);

            SubmissionResult result = SesOutcomeMapper.MapException(
                exception,
                TransportInstanceId,
                SesRequestTiming.AfterPossibleSend);

            Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
            Assert.Null(result.TransportReceiptId);
            Assert.Null(result.RetryAfter);
            Assert.Equal(SesOutcomeMapper.ProviderRejectionPhaseEvidence, result.PhaseEvidence);
            SubmissionResult.Invariants.Validate(result);
        }
    }

    [Fact]
    public void MapException_Classifies_Modeled_Permanent_Rejections_As_Permanent()
    {
        foreach (Type type in PermanentTypes)
        {
            AmazonServiceException exception = Modeled(
                type,
                "permanently rejected",
                HttpStatusCode.BadRequest);

            SubmissionResult result = SesOutcomeMapper.MapException(
                exception,
                TransportInstanceId,
                SesRequestTiming.AfterPossibleSend);

            Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, result.Outcome);
            Assert.Null(result.TransportReceiptId);
            Assert.Null(result.RetryAfter);
            SubmissionResult.Invariants.Validate(result);
        }
    }

    [Fact]
    public void MapException_Classifies_Modeled_Policy_Blocks_As_PolicyBlocked()
    {
        foreach (Type type in PolicyTypes)
        {
            AmazonServiceException exception = Modeled(
                type,
                "policy block",
                HttpStatusCode.BadRequest);

            SubmissionResult result = SesOutcomeMapper.MapException(
                exception,
                TransportInstanceId,
                SesRequestTiming.AfterPossibleSend);

            Assert.Equal(SubmissionOutcome.PolicyBlocked, result.Outcome);
            Assert.Null(result.TransportReceiptId);
            Assert.Null(result.RetryAfter);
            SubmissionResult.Invariants.Validate(result);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, SubmissionOutcome.NotAcceptedTransient)]
    [InlineData(HttpStatusCode.InternalServerError, SubmissionOutcome.NotAcceptedTransient)]
    [InlineData((HttpStatusCode)502, SubmissionOutcome.NotAcceptedTransient)]
    [InlineData(HttpStatusCode.ServiceUnavailable, SubmissionOutcome.NotAcceptedTransient)]
    [InlineData(HttpStatusCode.BadRequest, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.NotFound, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.Gone, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(HttpStatusCode.Forbidden, SubmissionOutcome.PolicyBlocked)]
    public void MapException_Classifies_Generic_Status_Codes(HttpStatusCode status, SubmissionOutcome expected)
    {
        AmazonServiceException exception = Generic(status);

        SubmissionResult result = SesOutcomeMapper.MapException(
            exception,
            TransportInstanceId,
            SesRequestTiming.AfterPossibleSend);

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public void MapException_Timeout_Status_After_Possible_Send_Is_Unknown()
    {
        foreach (HttpStatusCode status in new[]
        {
            HttpStatusCode.RequestTimeout,
            HttpStatusCode.GatewayTimeout,
        })
        {
            SubmissionResult result = SesOutcomeMapper.MapException(
                Generic(status),
                TransportInstanceId,
                SesRequestTiming.AfterPossibleSend);

            Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
            Assert.Null(result.TransportReceiptId);
            Assert.Null(result.RetryAfter);
            Assert.Contains(
                "possible handoff",
                result.PhaseEvidence,
                StringComparison.OrdinalIgnoreCase);
            SubmissionResult.Invariants.Validate(result);
        }
    }

    [Fact]
    public void MapException_Timeout_Status_Before_Send_Is_Transient()
    {
        foreach (HttpStatusCode status in new[]
        {
            HttpStatusCode.RequestTimeout,
            HttpStatusCode.GatewayTimeout,
        })
        {
            SubmissionResult result = SesOutcomeMapper.MapException(
                Generic(status),
                TransportInstanceId,
                SesRequestTiming.BeforeSend);

            Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
            Assert.Null(result.TransportReceiptId);
            Assert.Null(result.RetryAfter);
            SubmissionResult.Invariants.Validate(result);
        }
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(TimeoutException))]
    public void MapTransportFailure_Timeout_After_Possible_Send_Is_Unknown(Type exceptionType)
    {
        Exception failure = (Exception)Activator.CreateInstance(exceptionType)!;

        SubmissionResult result = SesOutcomeMapper.MapTransportFailure(
            failure,
            TransportInstanceId,
            SesRequestTiming.AfterPossibleSend);

        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Contains(
            "possible handoff",
            result.PhaseEvidence,
            StringComparison.OrdinalIgnoreCase);
        SubmissionResult.Invariants.Validate(result);
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TaskCanceledException))]
    [InlineData(typeof(TimeoutException))]
    public void MapTransportFailure_Timeout_Before_Send_Is_Transient(Type exceptionType)
    {
        Exception failure = (Exception)Activator.CreateInstance(exceptionType)!;

        SubmissionResult result = SesOutcomeMapper.MapTransportFailure(
            failure,
            TransportInstanceId,
            SesRequestTiming.BeforeSend);

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public void MapTransportFailure_Unclassified_Failure_Is_Unknown()
    {
        Exception[] failures =
        [
            new HttpRequestException("connection failed before any response"),
            new SocketException(),
            new InvalidOperationException("unexpected local failure"),
        ];

        foreach (Exception failure in failures)
        {
            foreach (SesRequestTiming timing in new[]
            {
                SesRequestTiming.BeforeSend,
                SesRequestTiming.AfterPossibleSend,
            })
            {
                SubmissionResult result = SesOutcomeMapper.MapTransportFailure(
                    failure,
                    TransportInstanceId,
                    timing);

                Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
                Assert.Null(result.TransportReceiptId);
                Assert.Null(result.RetryAfter);
                SubmissionResult.Invariants.Validate(result);
            }
        }
    }

    [Fact]
    public void MapException_Does_Not_Use_Message_Text_And_Does_Not_Echo_It()
    {
        const string Sentinel = "SUPERSECRETTOKEN_123";

        AmazonServiceException permanent = Modeled(
            typeof(MessageRejectedException),
            $"ThrottlingException: rate limit exceeded; retry later. {Sentinel}",
            HttpStatusCode.BadRequest);

        AmazonServiceException transient = Modeled(
            typeof(TooManyRequestsException),
            $"Message rejected permanently: invalid recipient. {Sentinel}",
            HttpStatusCode.TooManyRequests);

        AmazonServiceException policy = Generic(
            HttpStatusCode.Forbidden,
            $"503 service unavailable; please retry. {Sentinel}");

        Assert.Equal(
            SubmissionOutcome.NotAcceptedPermanent,
            SesOutcomeMapper.MapException(permanent, TransportInstanceId).Outcome);
        Assert.Equal(
            SubmissionOutcome.NotAcceptedTransient,
            SesOutcomeMapper.MapException(transient, TransportInstanceId).Outcome);
        Assert.Equal(
            SubmissionOutcome.PolicyBlocked,
            SesOutcomeMapper.MapException(policy, TransportInstanceId).Outcome);

        AmazonServiceException unclassified = Generic(
            HttpStatusCode.NotImplemented,
            $"unclassified provider failure {Sentinel}");

        SubmissionResult unknown = SesOutcomeMapper.MapException(
            unclassified,
            TransportInstanceId,
            SesRequestTiming.AfterPossibleSend);

        Assert.Equal(SubmissionOutcome.Unknown, unknown.Outcome);
        Assert.Null(unknown.TransportReceiptId);
        Assert.Null(unknown.RetryAfter);
        Assert.DoesNotContain(
            Sentinel,
            unknown.ProviderDiagnostic ?? string.Empty,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Sentinel,
            unknown.PhaseEvidence ?? string.Empty,
            StringComparison.Ordinal);
        SubmissionResult.Invariants.Validate(unknown);
    }

    [Fact]
    public void MapException_Unclassified_Status_Is_Unknown_Both_Timings()
    {
        foreach (HttpStatusCode status in new[]
        {
            HttpStatusCode.NotImplemented,
            (HttpStatusCode)0,
        })
        {
            foreach (SesRequestTiming timing in new[]
            {
                SesRequestTiming.BeforeSend,
                SesRequestTiming.AfterPossibleSend,
            })
            {
                SubmissionResult result = SesOutcomeMapper.MapException(
                    Generic(status),
                    TransportInstanceId,
                    timing);

                Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
                Assert.Null(result.TransportReceiptId);
                Assert.Null(result.RetryAfter);
                SubmissionResult.Invariants.Validate(result);
            }
        }
    }

    [Fact]
    public void MapSendResponse_Null_Response_Throws_ArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => SesOutcomeMapper.MapSendResponse(null!, TransportInstanceId));
    }

    [Fact]
    public void Mapper_Rejects_Blank_Transport_Instance_Id()
    {
        AmazonServiceException exception = Generic(HttpStatusCode.InternalServerError);

        Assert.Throws<ArgumentException>(
            () => SesOutcomeMapper.MapSendResponse(
                new SendEmailResponse
                {
                    HttpStatusCode = HttpStatusCode.OK,
                    MessageId = "ses-message-003",
                },
                " "));
        Assert.Throws<ArgumentException>(
            () => SesOutcomeMapper.MapException(exception, ""));
        Assert.Throws<ArgumentException>(
            () => SesOutcomeMapper.MapTransportFailure(
                new TimeoutException(),
                "   ",
                SesRequestTiming.BeforeSend));
    }

    private static AmazonServiceException Generic(HttpStatusCode status)
    {
        return new AmazonServiceException(
            "provider failure",
            ErrorType.Unknown,
            "TestError",
            "request-local-fixture",
            status);
    }

    private static AmazonServiceException Generic(HttpStatusCode status, string message)
    {
        return new AmazonServiceException(
            message,
            ErrorType.Unknown,
            "TestError",
            "request-local-fixture",
            status);
    }

    private static AmazonServiceException Modeled(
        Type exceptionType,
        string message,
        HttpStatusCode statusCode)
    {
        return (AmazonServiceException)Activator.CreateInstance(
            exceptionType,
            message,
            ErrorType.Unknown,
            "TestError",
            "request-local-fixture",
            statusCode)!;
    }
}