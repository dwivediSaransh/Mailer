using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused contract tests for the provider-neutral submission port and its five typed
/// outcomes. Local fixture only: no live provider, SES, SMTP server or real recipient is used.
/// </summary>
public sealed class TransportPortTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly SubmissionOutcome[] NonAcceptanceOutcomes =
    [
        SubmissionOutcome.NotAcceptedTransient,
        SubmissionOutcome.NotAcceptedPermanent,
        SubmissionOutcome.PolicyBlocked,
        SubmissionOutcome.Unknown
    ];

    private static TransportSubmission CreateRequest() => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = "recipient@example.invalid"
        },
        ContentRef = "content_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture"
        }
    };

    [Fact]
    public void Envelope_exposes_exactly_one_canonical_recipient()
    {
        TransportSubmission request = CreateRequest();

        Assert.IsType<TransportRecipient>(request.Recipient);
        Assert.Equal("recipient_local_fixture", request.Recipient.RecipientId);
        Assert.Equal("recipient@example.invalid", request.Recipient.Address);

        PropertyInfo[] recipientProperties = typeof(TransportSubmission)
            .GetProperties()
            .Where(property => property.PropertyType == typeof(TransportRecipient))
            .ToArray();

        Assert.Single(recipientProperties);
        Assert.Equal("Recipient", recipientProperties[0].Name);
        Assert.DoesNotContain(
            typeof(TransportSubmission).GetProperties(),
            property => property.Name.Contains("Recipients", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Transport_port_takes_one_request_and_returns_one_typed_result()
    {
        MethodInfo submit = typeof(IEmailTransport).GetMethod(nameof(IEmailTransport.SubmitAsync))!;

        Assert.Equal(typeof(Task<SubmissionResult>), submit.ReturnType);
        ParameterInfo[] parameters = submit.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(TransportSubmission), parameters[0].ParameterType);
        Assert.Equal(typeof(CancellationToken), parameters[1].ParameterType);
    }

    [Fact]
    public void Outcome_enum_has_exactly_the_five_typed_values()
    {
        SubmissionOutcome[] values = Enum.GetValues<SubmissionOutcome>();

        Assert.Equal(5, values.Length);
        Assert.Equal(
            new[]
            {
                SubmissionOutcome.AcceptedByTransport,
                SubmissionOutcome.NotAcceptedTransient,
                SubmissionOutcome.NotAcceptedPermanent,
                SubmissionOutcome.PolicyBlocked,
                SubmissionOutcome.Unknown
            }
                .OrderBy(value => value)
                .ToArray(),
            values.OrderBy(value => value).ToArray());

        Assert.NotEqual(SubmissionOutcome.Unknown, SubmissionOutcome.NotAcceptedTransient);
    }

    [Fact]
    public void Envelope_rejects_blank_or_missing_required_identity()
    {
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { TenantId = " " }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { MessageId = string.Empty }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { AttemptId = null! }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { RouteVersionId = "" }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { SenderIdentityId = "   " }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { ContentRef = "" }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { ContentHash = "" }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with
            {
                Recipient = new TransportRecipient { RecipientId = "", Address = "recipient@example.invalid" }
            }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with
            {
                Recipient = new TransportRecipient { RecipientId = "recipient_local_fixture", Address = "   " }
            }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { RenderedMime = Array.Empty<byte>() }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { RenderedMime = null! }));
        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(CreateRequest() with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }));
    }

    [Fact]
    public void Envelope_metadata_is_allowlisted_scalar_only()
    {
        TransportSubmission allowed = CreateRequest() with
        {
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture",
                [TransportSubmission.TransportMetadataKeys.Locale] = "en"
            }
        };

        TransportSubmission.Invariants.Validate(allowed);

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with
            {
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["provider_ses"] = "us-east-1"
                }
            }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with
            {
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.CorrelationId] = "   "
                }
            }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with
            {
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.Locale] = new string('x', 257)
                }
            }));

        Assert.Throws<ArgumentException>(() => TransportSubmission.Invariants.Validate(
            CreateRequest() with { Metadata = null! }));
    }

    [Fact]
    public void Accepted_by_transport_requires_an_opaque_receipt_id()
    {
        SubmissionResult accepted = new()
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = "receipt-local-fixture-001"
        };

        SubmissionResult.Invariants.Validate(accepted);
        Assert.Equal("receipt-local-fixture-001", accepted.TransportReceiptId);

        // Any non-blank opaque string is a valid receipt; no provider object is accepted.
        SubmissionResult opaque = new()
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = "r-<arbitrary>"
        };
        SubmissionResult.Invariants.Validate(opaque);
        Assert.Equal("r-<arbitrary>", opaque.TransportReceiptId);

        Assert.Throws<ArgumentException>(() => SubmissionResult.Invariants.Validate(new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = null!
        }));
    }

    [Theory]
    [InlineData(SubmissionOutcome.NotAcceptedTransient)]
    [InlineData(SubmissionOutcome.NotAcceptedPermanent)]
    [InlineData(SubmissionOutcome.PolicyBlocked)]
    [InlineData(SubmissionOutcome.Unknown)]
    public void Non_acceptance_outcomes_must_not_claim_a_receipt(SubmissionOutcome outcome)
    {
        SubmissionResult withReceipt = new()
        {
            Outcome = outcome,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = "receipt-local-fixture-001"
        };

        Assert.Throws<ArgumentException>(() => SubmissionResult.Invariants.Validate(withReceipt));

        SubmissionResult clean = new()
        {
            Outcome = outcome,
            TransportInstanceId = "transport_local_fixture"
        };
        SubmissionResult.Invariants.Validate(clean);
    }

    [Fact]
    public void Retry_after_is_only_allowed_for_proven_transient()
    {
        SubmissionResult transient = new()
        {
            Outcome = SubmissionOutcome.NotAcceptedTransient,
            TransportInstanceId = "transport_local_fixture",
            RetryAfter = TimeSpan.FromSeconds(30)
        };
        SubmissionResult.Invariants.Validate(transient);

        foreach (SubmissionOutcome outcome in NonAcceptanceOutcomes.Where(value => value != SubmissionOutcome.NotAcceptedTransient))
        {
            Assert.Throws<ArgumentException>(() => SubmissionResult.Invariants.Validate(new SubmissionResult
            {
                Outcome = outcome,
                TransportInstanceId = "transport_local_fixture",
                RetryAfter = TimeSpan.FromSeconds(30)
            }));
        }

        Assert.Throws<ArgumentException>(() => SubmissionResult.Invariants.Validate(new SubmissionResult
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = "receipt-local-fixture-001",
            RetryAfter = TimeSpan.FromSeconds(30)
        }));
    }

    [Fact]
    public void Ports_assembly_does_not_reference_vendor_sdk_types()
    {
        string[] forbiddenFragments = ["AWSSDK", "Amazon.", "Postal", "Mailgun", "SendGrid", "SesClient"];
        string[] referenced = typeof(IEmailTransport).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .ToArray()!;

        foreach (string fragment in forbiddenFragments)
        {
            Assert.DoesNotContain(referenced, name => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void Submission_result_serializes_opaque_receipt_without_vendor_keys()
    {
        SubmissionResult accepted = new()
        {
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportInstanceId = "transport_local_fixture",
            TransportReceiptId = "receipt-local-fixture-001"
        };

        string json = JsonSerializer.Serialize(accepted, JsonOptions);
        using JsonDocument document = JsonDocument.Parse(json);

        Assert.Equal("receipt-local-fixture-001", document.RootElement.GetProperty("transportReceiptId").GetString());
        Assert.False(document.RootElement.TryGetProperty("success", out _));
        Assert.DoesNotContain(json, "aws", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(json, "mailgun", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(json, "sendgrid", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(json, "postal", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(json, "amazon", StringComparison.OrdinalIgnoreCase);
    }
}