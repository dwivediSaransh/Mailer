using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mailer.Contracts;
using Mailer.Infrastructure.Observability;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for the redacted telemetry projection: trace identity, queue age, attempt and
/// outcome survive, unknown attempts are flagged, the suppression decision is carried rather than
/// computed, and the property projection has a fixed key set with no body, address or OTP content.
/// Tenant labels are bounded and allowlisted, collapsing to the fallback otherwise. Pure in-memory
/// checks: no transport, database or provider.
/// </summary>
public sealed class TelemetryTests
{
    private static readonly DateTimeOffset EnqueuedAt = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset ObservedAt = EnqueuedAt.AddSeconds(42.5);

    private static readonly IReadOnlySet<string> AllowedTenants =
        new HashSet<string>(StringComparer.Ordinal) { "acme", "globex", "acme.globex" };

    private static RedactedTelemetryRecord Record(
        DeliveryEventType outcome = DeliveryEventType.AcceptedByTransport,
        int attemptNumber = 3,
        bool isSuppressed = false,
        string? tenantId = "acme",
        DateTimeOffset? enqueuedAt = null,
        DateTimeOffset? observedAt = null)
    {
        return MailerTelemetry.CreateRecord(
            traceId: "4bf92f3577b34da6a3ce929d0e0e4736",
            messageId: "11111111-2222-3333-4444-555555555555",
            tenantId: tenantId,
            routeVersionId: "route-2026-12-21",
            enqueuedAt: enqueuedAt ?? EnqueuedAt,
            observedAt: observedAt ?? ObservedAt,
            attemptNumber: attemptNumber,
            outcome: outcome,
            isSuppressed: isSuppressed,
            allowedTenantLabels: AllowedTenants);
    }

    [Fact]
    public void CreateRecord_ReportsTraceIdQueueAgeAttemptAndOutcome()
    {
        RedactedTelemetryRecord record = Record();

        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", record.TraceId);
        Assert.Equal("11111111-2222-3333-4444-555555555555", record.MessageId);
        Assert.Equal("route-2026-12-21", record.RouteVersionId);
        Assert.Equal(42.5, record.QueueAgeSeconds);
        Assert.Equal(3, record.AttemptNumber);
        Assert.Equal(DeliveryEventType.AcceptedByTransport, record.Outcome);
        Assert.False(record.IsUnknownOutcome);
        Assert.False(record.IsSuppressed);
        Assert.Equal("acme", record.TenantLabel);
    }

    [Fact]
    public void CreateRecord_MarksUnknownOutcomeAndZeroAttemptForAnUnknownAttempt()
    {
        RedactedTelemetryRecord record = Record(
            outcome: DeliveryEventType.Unknown,
            attemptNumber: 0);

        Assert.Equal(DeliveryEventType.Unknown, record.Outcome);
        Assert.True(record.IsUnknownOutcome);
        Assert.Equal(0, record.AttemptNumber);
    }

    [Fact]
    public void CreateRecord_CarriesTheSuppressionDecisionWithoutComputingIt()
    {
        Assert.True(Record(isSuppressed: true).IsSuppressed);
        Assert.False(Record(isSuppressed: false).IsSuppressed);
    }

    [Fact]
    public void CreateRecord_ClampsANegativeQueueAgeToZero()
    {
        RedactedTelemetryRecord record = Record(
            enqueuedAt: ObservedAt.AddSeconds(5),
            observedAt: ObservedAt);

        Assert.Equal(0, record.QueueAgeSeconds);
    }

    [Fact]
    public void ToRedactedProperties_EmitsExactlyTheSafeKeys()
    {
        IReadOnlyDictionary<string, object?> properties = MailerTelemetry.ToRedactedProperties(Record());

        string[] expected =
        [
            "attempt_number",
            "is_suppressed",
            "is_unknown_outcome",
            "message_id",
            "outcome",
            "queue_age_seconds",
            "route_version_id",
            "tenant_label",
            "trace_id",
        ];

        Assert.Equal(
            expected.OrderBy(key => key, StringComparer.Ordinal),
            properties.Keys.OrderBy(key => key, StringComparer.Ordinal));
    }

    [Fact]
    public void ToRedactedProperties_NeverCarriesContentValues()
    {
        RedactedTelemetryRecord record = Record(
            outcome: DeliveryEventType.Unknown,
            attemptNumber: 0,
            tenantId: "acme");
        IReadOnlyDictionary<string, object?> properties = MailerTelemetry.ToRedactedProperties(record);

        foreach (object? value in properties.Values)
        {
            string text = value?.ToString() ?? string.Empty;

            Assert.False(text.Contains("super-secret-body", StringComparison.Ordinal));
                        Assert.False(text.Contains("user@example.com", StringComparison.Ordinal));
                        Assert.False(text.Contains("123456", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ToRedactedProperties_HasNoContentKeys()
    {
        IReadOnlyDictionary<string, object?> properties = MailerTelemetry.ToRedactedProperties(Record());
        HashSet<string> allowed = new(properties.Keys, StringComparer.Ordinal);

        foreach (string forbidden in new[]
        {
            "body",
            "subject",
            "recipient",
            "recipient_address",
            "sender_address",
            "otp",
            "email",
            "payload",
        })
        {
            Assert.False(allowed.Contains(forbidden), $"The projection must not emit the '{forbidden}' key.");
        }
    }

    [Fact]
    public void ToRedactedProperties_RejectsNullRecord()
    {
        Assert.Throws<ArgumentNullException>(() => MailerTelemetry.ToRedactedProperties(null!));
    }

    [Fact]
    public void RedactedTelemetryRecord_HasNoContentFields()
    {
        PropertyInfo[] properties = typeof(RedactedTelemetryRecord).GetProperties(
            BindingFlags.Public | BindingFlags.Instance);

        Assert.Equal(9, properties.Length);

        foreach (PropertyInfo property in properties)
                {
                    foreach (string forbidden in new[]
                    {
                        "Body",
                        "Subject",
                        "Recipient",
                        "Sender",
                        "Otp",
                        "Email",
                        "Payload",
                    })
                    {
                        Assert.False(
                            forbidden.Equals(property.Name, StringComparison.OrdinalIgnoreCase),
                            $"The record must not carry a '{forbidden}' field.");
                    }
                }
    }

    [Fact]
    public void BoundTenantLabel_PreservesAnAllowlistedBoundedLabel()
    {
        Assert.Equal("acme", MailerTelemetry.BoundTenantLabel("acme", AllowedTenants));
        Assert.Equal("acme.globex", MailerTelemetry.BoundTenantLabel("acme.globex", AllowedTenants));
        Assert.Equal("acme", MailerTelemetry.BoundTenantLabel("  acme  ", AllowedTenants));
    }

    [Fact]
    public void BoundTenantLabel_CollapsesAnOverlongLabel()
    {
        string overlong = new string('a', MailerTelemetry.MaxTenantLabelLength + 1);

        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel(overlong));
    }

    [Fact]
    public void BoundTenantLabel_CollapsesAnAddressShapedLabel()
    {
        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel("user@example.com"));
        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel("a@b"));
    }

    [Fact]
    public void BoundTenantLabel_CollapsesANonAllowlistedLabel()
    {
        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel("initech", AllowedTenants));
        Assert.Equal("initech", MailerTelemetry.BoundTenantLabel("initech"));
    }

    [Fact]
    public void BoundTenantLabel_CollapsesBlankAndNullInput()
    {
        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel(null));
        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, MailerTelemetry.BoundTenantLabel("   "));
    }

    [Fact]
    public void CreateRecord_BoundsTheTenantEvenWhenNoAllowlistIsSupplied()
    {
        RedactedTelemetryRecord record = MailerTelemetry.CreateRecord(
            traceId: "4bf92f3577b34da6a3ce929d0e0e4736",
            messageId: "11111111-2222-3333-4444-555555555555",
            tenantId: "user@example.com",
            routeVersionId: "route-2026-12-21",
            enqueuedAt: EnqueuedAt,
            observedAt: ObservedAt,
            attemptNumber: 1,
            outcome: DeliveryEventType.PolicyBlocked,
            isSuppressed: true);

        Assert.Equal(MailerTelemetry.UnboundedTenantFallback, record.TenantLabel);
        Assert.True(record.IsSuppressed);
    }

    [Fact]
    public void CreateRecord_RejectsNegativeAttemptNumbers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Record(attemptNumber: -1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("trace with space")]
    [InlineData("user@example.com")]
    public void CreateRecord_RejectsUnsafeOrBlankIdentityFields(string identity)
    {
        Assert.Throws<ArgumentException>(() => MailerTelemetry.CreateRecord(
            traceId: identity,
            messageId: "11111111-2222-3333-4444-555555555555",
            tenantId: "acme",
            routeVersionId: "route-2026-12-21",
            enqueuedAt: EnqueuedAt,
            observedAt: ObservedAt,
            attemptNumber: 1,
            outcome: DeliveryEventType.Unknown,
            isSuppressed: false));
    }

    [Fact]
    public void CreateRecord_RejectsAnOverlongTraceId()
    {
        string overlong = new string('a', 200);

        Assert.Throws<ArgumentException>(() => MailerTelemetry.CreateRecord(
            traceId: overlong,
            messageId: "11111111-2222-3333-4444-555555555555",
            tenantId: "acme",
            routeVersionId: "route-2026-12-21",
            enqueuedAt: EnqueuedAt,
            observedAt: ObservedAt,
            attemptNumber: 1,
            outcome: DeliveryEventType.Unknown,
            isSuppressed: false));
    }
}