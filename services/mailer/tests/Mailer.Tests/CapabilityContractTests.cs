using System;
using System.Linq;
using System.Reflection;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused contract tests for the reconciliation retry policy and the transport capability
/// decision. Local fixture only: no live provider, SES, SMTP server, database or real
/// recipient is used. Every assertion pins one edge of the rule: an explicit Unsupported or
/// Unknown state is not support, only a proven preacceptance transient non-acceptance
/// authorizes retry, and no result claims inbox delivery.
/// </summary>
public sealed class CapabilityContractTests
{
    private const string TenantId = "tenant_local_fixture";
    private const string MessageId = "message_local_fixture";
    private const string AttemptId = "attempt_local_fixture";
    private const string RouteVersionId = "route_local_v1";
    private const string TransportInstanceId = "transport_local_fixture";

    private static ReconciliationResult Result(
        ReconciliationStatus status,
        ReconciliationDisposition disposition,
        bool resendAuthorized) => new()
    {
        Status = status,
        Disposition = disposition,
        AttemptId = AttemptId,
        TransportInstanceId = TransportInstanceId,
        ResendAuthorized = resendAuthorized
    };

    private static ReconciliationResult AcceptedWithReceipt() => Result(
        ReconciliationStatus.ReconciledAcceptedByTransport,
        ReconciliationDisposition.RecordAccepted,
        resendAuthorized: false) with
    {
        TransportReceiptId = "receipt_local_fixture"
    };

    private static TransportCapabilities Report(
        TransportCapabilityState submitState,
        string? submitReason = null,
        string extraCapabilityName = TransportCapabilities.KnownCapabilityNames.BatchSubmit,
        TransportCapabilityState extraState = TransportCapabilityState.Unsupported,
        string? extraReason = "not implemented by this fixture") => new()
    {
        TransportInstanceId = TransportInstanceId,
        Capabilities =
        [
            new TransportCapability
            {
                Name = TransportCapabilities.KnownCapabilityNames.Submit,
                State = submitState,
                Reason = submitReason
            },
            new TransportCapability
            {
                Name = extraCapabilityName,
                State = extraState,
                Reason = extraReason
            }
        ]
    };

    [Fact]
    public void Supported_submit_is_the_only_state_that_permits_submission()
    {
        Assert.True(TransportCapabilityDecision.CanSubmit(Report(
            TransportCapabilityState.Supported)));

        Assert.False(TransportCapabilityDecision.CanSubmit(Report(
            TransportCapabilityState.Unsupported,
            "no submit endpoint configured")));

        Assert.False(TransportCapabilityDecision.CanSubmit(Report(
            TransportCapabilityState.Unknown,
            "vendor submit capability not introspected")));
    }

    [Fact]
    public void Undeclared_submit_is_not_support_and_other_capabilities_are_evaluated_separately()
    {
        TransportCapabilities report = Report(TransportCapabilityState.Supported);

        // The report never declares submit under another name; a lookup for it must be null.
        Assert.Null(report.Find("submit_v2"));
        Assert.Null(TransportCapabilityDecision.Find(report, "submit_v2"));
        Assert.False(TransportCapabilityDecision.CanUse(report, "submit_v2"));

        // A supported submit does not imply the batch capability is supported.
        Assert.True(TransportCapabilityDecision.CanSubmit(report));
        Assert.False(TransportCapabilityDecision.CanUse(
            report, TransportCapabilities.KnownCapabilityNames.BatchSubmit));
        Assert.Equal(
            TransportCapabilityState.Unsupported,
            report.Find(TransportCapabilities.KnownCapabilityNames.BatchSubmit)!.State);
    }

    [Fact]
    public void Malformed_capability_reports_fail_closed_instead_of_guessing()
    {
        Assert.Throws<ArgumentException>(() => TransportCapabilityDecision.CanSubmit(
            new TransportCapabilities
            {
                TransportInstanceId = TransportInstanceId,
                Capabilities =
                [
                    new TransportCapability
                    {
                        Name = TransportCapabilities.KnownCapabilityNames.Submit,
                        State = TransportCapabilityState.Unsupported
                    }
                ]
            }));

        Assert.Throws<ArgumentException>(() => TransportCapabilityDecision.CanSubmit(
            new TransportCapabilities
            {
                TransportInstanceId = TransportInstanceId,
                Capabilities =
                [
                    new TransportCapability
                    {
                        Name = TransportCapabilities.KnownCapabilityNames.Submit,
                        State = TransportCapabilityState.Supported,
                        Reason = "forbidden for supported"
                    }
                ]
            }));

        Assert.Throws<ArgumentException>(() => TransportCapabilityDecision.CanSubmit(
            new TransportCapabilities
            {
                TransportInstanceId = TransportInstanceId,
                Capabilities =
                [
                    new TransportCapability
                    {
                        Name = TransportCapabilities.KnownCapabilityNames.Submit,
                        State = TransportCapabilityState.Unknown,
                        Reason = "unknown"
                    },
                    new TransportCapability
                    {
                        Name = TransportCapabilities.KnownCapabilityNames.Submit,
                        State = TransportCapabilityState.Unsupported,
                        Reason = "duplicate"
                    }
                ]
            }));
    }

    [Fact]
    public void Accepted_by_transport_never_retries_and_never_claims_inbox_delivery()
    {
        ReconciliationDecision decision = ReconciliationPolicy.Decide(AcceptedWithReceipt());

        Assert.Equal(ReconciliationAction.DoNotRetry, decision.Action);
        Assert.False(AcceptedWithReceipt().ResendAuthorized);
        Assert.Equal("receipt_local_fixture", AcceptedWithReceipt().TransportReceiptId);

        // A transport receipt is correlation, not inbox delivery: the result exposes no
        // inbox, delivered or received member to claim that fact.
        string[] members = typeof(ReconciliationResult)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(property => property.Name)
            .ToArray();

        Assert.DoesNotContain(members, name =>
            name.Contains("inbox", StringComparison.OrdinalIgnoreCase)
            || name.Contains("delivered", StringComparison.OrdinalIgnoreCase)
            || name.Contains("received", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(members, name =>
            name.Contains("success", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Proven_preacceptance_transient_non_acceptance_is_the_only_retry()
    {
        ReconciliationResult transient = Result(
            ReconciliationStatus.ReconciledNotAcceptedTransient,
            ReconciliationDisposition.RecordNotAccepted,
            resendAuthorized: true);

        ReconciliationDecision decision = ReconciliationPolicy.Decide(transient);

        Assert.Equal(ReconciliationAction.AllowRetry, decision.Action);
        Assert.True(transient.ResendAuthorized);
        Assert.Equal(ReconciliationDisposition.RecordNotAccepted, transient.Disposition);
    }

    [Theory]
    [InlineData(ReconciliationStatus.ReconciledNotAcceptedPermanent,
        ReconciliationDisposition.RecordNotAccepted)]
    [InlineData(ReconciliationStatus.ReconciledPolicyBlocked,
        ReconciliationDisposition.RecordNotAccepted)]
    public void Permanent_and_policy_blocked_non_acceptance_never_retries(
        ReconciliationStatus status,
        ReconciliationDisposition disposition)
    {
        ReconciliationResult result = Result(status, disposition, resendAuthorized: false);

        ReconciliationDecision decision = ReconciliationPolicy.Decide(result);

        Assert.Equal(ReconciliationAction.DoNotRetry, decision.Action);
        Assert.False(result.ResendAuthorized);
    }

    [Theory]
    [InlineData(ReconciliationStatus.StillUnknown, ReconciliationDisposition.QuarantineUnknown,
        ReconciliationAction.QuarantineUnknown)]
    [InlineData(ReconciliationStatus.Unmatched, ReconciliationDisposition.EscalateForReview,
        ReconciliationAction.EscalateForReview)]
    public void Unknown_and_unmatched_are_quarantined_never_retried(
        ReconciliationStatus status,
        ReconciliationDisposition disposition,
        ReconciliationAction expected)
    {
        ReconciliationResult result = Result(status, disposition, resendAuthorized: false);

        ReconciliationDecision decision = ReconciliationPolicy.Decide(result);

        Assert.Equal(expected, decision.Action);
        Assert.False(result.ResendAuthorized);
        Assert.Equal(disposition, result.Disposition);
    }

    [Theory]
    [InlineData(ReconciliationStatus.ReconciledAcceptedByTransport, ReconciliationDisposition.RecordAccepted)]
    [InlineData(ReconciliationStatus.ReconciledNotAcceptedPermanent, ReconciliationDisposition.RecordNotAccepted)]
    [InlineData(ReconciliationStatus.ReconciledPolicyBlocked, ReconciliationDisposition.RecordNotAccepted)]
    [InlineData(ReconciliationStatus.StillUnknown, ReconciliationDisposition.QuarantineUnknown)]
    [InlineData(ReconciliationStatus.Unmatched, ReconciliationDisposition.EscalateForReview)]
    public void A_resend_flag_on_any_non_transient_status_is_contradictory_and_refused(
        ReconciliationStatus status,
        ReconciliationDisposition disposition)
    {
        ReconciliationResult contradictory = Result(status, disposition, resendAuthorized: true);

        Assert.Throws<ArgumentException>(() => ReconciliationPolicy.Decide(contradictory));
    }

    [Fact]
    public void A_transient_status_without_authorization_does_not_retry()
    {
        ReconciliationResult unprivileged = Result(
            ReconciliationStatus.ReconciledNotAcceptedTransient,
            ReconciliationDisposition.RecordNotAccepted,
            resendAuthorized: false);

        ReconciliationDecision decision = ReconciliationPolicy.Decide(unprivileged);

        Assert.Equal(ReconciliationAction.DoNotRetry, decision.Action);
        Assert.False(unprivileged.ResendAuthorized);
    }
}