using System;
using System.Collections.Generic;
using System.Linq;
using Mailer.Application.Intake;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.Incumbent;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0182: Focused tests for mapping the documented SendGrid v3 subset to a neutral message
/// (<see cref="MessageIntakeDto"/>) and scoped receipt (<see cref="SubmissionResult"/>), plus
/// fail-closed rejection of unsupported, spoofed, or ambiguous inputs.
/// Local fixture only; no real SendGrid account, credentials, network, or live email.
/// </summary>
public sealed class IncumbentMapperTests
{
    private static Scope CreateScope() => Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("transactional"));

    private static SendGridMappingContext CreateContext() => new()
    {
        Scope = CreateScope(),
        SenderIdentityId = "sender_local_fixture",
        ExpectedFromEmail = "no-reply@mail.invalid",
        TemplateVersion = 3,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
        CorrelationId = "corr_local_fixture",
        RecipientMode = RecipientValidationMode.Local
    };

    private static SendGridMailRequest CreateValidRequest(
        string recipientEmail = "recipient@example.invalid",
        IDictionary<string, string>? dynamicData = null) => new()
    {
        From = new SendGridEmailAddress("no-reply@mail.invalid"),
        TemplateId = "d-fixture-transactional-01",
        Personalizations =
        [
            new SendGridPersonalization
            {
                To = [new SendGridEmailAddress(recipientEmail)],
                DynamicTemplateData = dynamicData is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal) { ["first_name"] = "Fixture" }
                    : new Dictionary<string, string>(dynamicData, StringComparer.Ordinal)
            }
        ]
    };

    [Fact]
    public void Maps_supported_sendgrid_template_request_to_neutral_scoped_message()
    {
        var inputVars = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["order_id"] = "ord_fixture_100"
        };
        SendGridMailRequest request = CreateValidRequest("user@accepted.invalid", inputVars);
        SendGridMappingContext context = CreateContext();

        SendGridMappedMessage mapped = SendGridRequestMapper.MapToNeutralMessage(request, context);

        // Mutating the caller dictionary after mapping must not alter the mapped neutral message.
        inputVars["order_id"] = "mutated";

        Assert.Equal(context.Scope, mapped.Scope);
        Assert.Equal(context.SenderIdentityId, mapped.IntakeMessage.SenderIdentityId);
        Assert.Equal("d-fixture-transactional-01", mapped.IntakeMessage.TemplateId);
        Assert.Equal(3, mapped.IntakeMessage.TemplateVersion);
        Assert.Equal("corr_local_fixture", mapped.IntakeMessage.CorrelationId);
        Assert.Equal(context.ExpiresAt, mapped.IntakeMessage.ExpiresAt);

        Assert.Single(mapped.IntakeMessage.Recipients);
        Assert.Equal("user@accepted.invalid", mapped.IntakeMessage.Recipients[0].Address);
        Assert.Equal("ord_fixture_100", mapped.IntakeMessage.Variables["order_id"]);
    }

    [Fact]
    public void Maps_202_with_message_id_to_accepted_scoped_receipt()
    {
        Scope scope = CreateScope();
        var response = new SendGridResponseSnapshot
        {
            StatusCode = 202,
            MessageIdHeader = "sg_msg_local_fixture_001"
        };

        SendGridScopedReceipt receipt = SendGridRequestMapper.MapToScopedReceipt(
            response,
            scope,
            "sendgrid-fixture-01",
            "attempt_local_01");

        Assert.Equal(scope, receipt.Scope);
        Assert.Equal("attempt_local_01", receipt.AttemptId);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, receipt.Result.Outcome);
        Assert.Equal("sendgrid-fixture-01", receipt.Result.TransportInstanceId);
        Assert.Equal("sg_msg_local_fixture_001", receipt.Result.TransportReceiptId);
        Assert.Equal("sendgrid_v3_202_accepted", receipt.Result.PhaseEvidence);
    }

    [Theory]
    [InlineData(202, null, false, SubmissionOutcome.Unknown)]
    [InlineData(202, "   ", false, SubmissionOutcome.Unknown)]
    [InlineData(429, null, false, SubmissionOutcome.NotAcceptedTransient)]
    [InlineData(401, null, false, SubmissionOutcome.PolicyBlocked)]
    [InlineData(403, null, false, SubmissionOutcome.PolicyBlocked)]
    [InlineData(400, null, false, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(413, null, false, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(422, null, false, SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(500, null, false, SubmissionOutcome.Unknown)]
    [InlineData(502, null, false, SubmissionOutcome.Unknown)]
    [InlineData(503, null, false, SubmissionOutcome.Unknown)]
    [InlineData(504, null, false, SubmissionOutcome.Unknown)]
    [InlineData(202, "sg_msg_after_timeout", true, SubmissionOutcome.Unknown)]
    [InlineData(null, null, false, SubmissionOutcome.Unknown)]
    public void Maps_ambiguous_and_rejected_responses_without_claiming_receipt(
        int? statusCode,
        string? messageIdHeader,
        bool timedOutAfterWrite,
        SubmissionOutcome expectedOutcome)
    {
        var response = new SendGridResponseSnapshot
        {
            StatusCode = statusCode,
            MessageIdHeader = messageIdHeader,
            TimedOutAfterWrite = timedOutAfterWrite,
            RetryAfter = statusCode == 429 ? TimeSpan.FromSeconds(12) : null,
            ErrorMessage = "synthetic\r\nprovider diagnostic"
        };

        SendGridScopedReceipt receipt = SendGridRequestMapper.MapToScopedReceipt(
            response,
            CreateScope(),
            "sendgrid-fixture-01",
            "attempt_local_02");

        Assert.Equal(expectedOutcome, receipt.Result.Outcome);
        Assert.Null(receipt.Result.TransportReceiptId);
        Assert.DoesNotContain('\r', receipt.Result.ProviderDiagnostic ?? string.Empty);
        Assert.DoesNotContain('\n', receipt.Result.ProviderDiagnostic ?? string.Empty);

        if (expectedOutcome == SubmissionOutcome.NotAcceptedTransient)
        {
            Assert.Equal(TimeSpan.FromSeconds(12), receipt.Result.RetryAfter);
        }
        else
        {
            Assert.Null(receipt.Result.RetryAfter);
        }
    }

    [Fact]
    public void Truncates_oversized_provider_diagnostic_to_invariant_bound()
    {
        var response = new SendGridResponseSnapshot
        {
            StatusCode = 400,
            ErrorMessage = new string('x', SubmissionResult.Invariants.MaxDiagnosticLength + 128)
        };

        SendGridScopedReceipt receipt = SendGridRequestMapper.MapToScopedReceipt(
            response,
            CreateScope(),
            "sendgrid-fixture-01",
            "attempt_local_03");

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, receipt.Result.Outcome);
        Assert.Equal(SubmissionResult.Invariants.MaxDiagnosticLength, receipt.Result.ProviderDiagnostic!.Length);
    }

    [Fact]
    public void Rejects_spoofed_from_address()
    {
        SendGridMailRequest request = CreateValidRequest() with
        {
            From = new SendGridEmailAddress("spoofed@mail.invalid")
        };

        Assert.Throws<ArgumentException>(() =>
            SendGridRequestMapper.MapToNeutralMessage(request, CreateContext()));
    }

    [Fact]
    public void Rejects_multiple_personalizations_as_ambiguous_broadcast()
    {
        SendGridMailRequest request = CreateValidRequest() with
        {
            Personalizations =
            [
                new SendGridPersonalization { To = [new SendGridEmailAddress("a@example.invalid")] },
                new SendGridPersonalization { To = [new SendGridEmailAddress("b@example.invalid")] }
            ]
        };

        Assert.Throws<ArgumentException>(() =>
            SendGridRequestMapper.MapToNeutralMessage(request, CreateContext()));
    }

    [Fact]
    public void Rejects_unsupported_cc_bcc_content_attachments_and_scheduling()
    {
        SendGridMailRequest baseRequest = CreateValidRequest();

        SendGridMailRequest withCc = baseRequest with
        {
            Personalizations =
            [
                baseRequest.Personalizations![0] with { Cc = [new SendGridEmailAddress("cc@example.invalid")] }
            ]
        };
        SendGridMailRequest withBcc = baseRequest with
        {
            Personalizations =
            [
                baseRequest.Personalizations![0] with { Bcc = [new SendGridEmailAddress("bcc@example.invalid")] }
            ]
        };
        SendGridMailRequest withContent = baseRequest with
        {
            Content = [new SendGridContent("text/plain", "raw body")]
        };
        SendGridMailRequest withAttachment = baseRequest with
        {
            Attachments = [new SendGridAttachment("ZGF0YQ==", "doc.txt", "text/plain")]
        };
        SendGridMailRequest withSendAt = baseRequest with { SendAt = 1735689600 };
        SendGridMailRequest withIpPool = baseRequest with { IpPoolName = "pool-a" };
        SendGridMailRequest withMailSettings = baseRequest with { HasMailSettings = true };
        SendGridMailRequest withTrackingSettings = baseRequest with { HasTrackingSettings = true };

        SendGridMappingContext context = CreateContext();

        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withCc, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withBcc, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withContent, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withAttachment, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withSendAt, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withIpPool, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withMailSettings, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withTrackingSettings, context));
    }

    [Fact]
    public void Rejects_display_name_header_injection_and_non_fixture_recipient_in_local_mode()
    {
        SendGridMappingContext context = CreateContext();

        SendGridMailRequest withDisplayName = CreateValidRequest() with
        {
            Personalizations =
            [
                new SendGridPersonalization
                {
                    To = [new SendGridEmailAddress("user@example.invalid", "Display Name")]
                }
            ]
        };
        SendGridMailRequest withHeaderInjection = CreateValidRequest("user@example.invalid\r\nBcc: evil@example.invalid");
        SendGridMailRequest withNonFixture = CreateValidRequest("user@contoso.org");

        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withDisplayName, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withHeaderInjection, context));
        Assert.Throws<ArgumentException>(() => SendGridRequestMapper.MapToNeutralMessage(withNonFixture, context));
    }

    [Fact]
    public void Rejects_default_scope_and_invalid_receipt_inputs()
    {
        var response = new SendGridResponseSnapshot { StatusCode = 202, MessageIdHeader = "sg_1" };

        Assert.Throws<ArgumentException>(() =>
            SendGridRequestMapper.MapToScopedReceipt(response, default, "sendgrid-fixture-01", "attempt_01"));
        Assert.Throws<ArgumentException>(() =>
            SendGridRequestMapper.MapToScopedReceipt(response, CreateScope(), " ", "attempt_01"));
        Assert.Throws<ArgumentException>(() =>
            SendGridRequestMapper.MapToScopedReceipt(response, CreateScope(), "sendgrid-fixture-01", ""));
    }

    [Fact]
    public void Core_assemblies_contain_no_sendgrid_vendor_types()
    {
        var coreAssemblies = new[]
        {
            typeof(Message).Assembly,
            typeof(MessageIntakeDto).Assembly,
            typeof(TransportSubmission).Assembly,
            typeof(RecipientValidator).Assembly
        };

        foreach (var assembly in coreAssemblies)
        {
            Assert.DoesNotContain(
                assembly.GetTypes(),
                type => (type.FullName ?? string.Empty).Contains("SendGrid", StringComparison.OrdinalIgnoreCase));
        }
    }
}
