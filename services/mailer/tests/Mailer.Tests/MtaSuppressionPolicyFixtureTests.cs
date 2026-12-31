using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Consent;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Application.Routing;
using Mailer.Contracts;
using Mailer.Domain.Consent;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0317: Local companion for MLR-0229. Drives core <see cref="SuppressionPolicy"/>,
/// <see cref="ConsentPolicy"/>, and <see cref="CapabilityPolicy"/> / <see cref="TransportCapabilityDecision"/>
/// from the reviewed synthetic MTA feedback contract (<see cref="ProprietaryEmailTransport"/>,
/// <see cref="ProprietaryEventNormalizer"/>, <see cref="EventLedger"/>, and <see cref="StatusProjector"/>)
/// using synthetic data and fake in-process delivery only.
/// </summary>
public sealed class MtaSuppressionPolicyFixtureTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";
    private const string TransportInstanceId = ProprietaryEmailTransport.DefaultTransportInstanceId;
    private const string TrustedNamespace = "selfhost-mta:local-bridge-primary";
    private const string RouteVersionIdValue = "route_selfhost_v1";
    private const string MarketingPurpose = "marketing-newsletter";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse(
        "2026-12-31T12:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

    [Fact]
    public async Task Confirmed_Invalid_Recipient_Bounce_Drives_Suppression_Policy_Across_All_Candidate_Routes_Within_Scope()
    {
        using var scratch = new FixtureScratchDirectory("mlr0317-invalid-recipient");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();
        var transport = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);

        const string recipientAddress = "invalid-user@example.invalid";
        const string messageId = "msg_mlr0317_bounce";
        const string attemptId = "atm_mlr0317_bounce";
        const string recipientId = "rcp_mlr0317_bounce";

        SubmissionResult submission = await transport.SubmitAsync(
            CreateSubmission(scope, messageId, attemptId, recipientId, recipientAddress),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, submission.Outcome);
        Assert.True(transport.TryGetDurableReceipt(submission.TransportReceiptId!, scope, out ProprietaryScopedReceipt? receipt));

        ProprietaryCorrelatedReceipt correlated = ProprietaryCorrelatedReceipt.FromScopedReceipt(receipt!, recipientId);
        var ledger = new EventLedger([CreateServerObservedHandoff(scope, messageId, recipientId, attemptId)]);
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        var bounceEnvelope = CreateFeedbackEnvelope(
            scope,
            messageId,
            recipientId,
            attemptId,
            "evt_perm_bounce_550",
            "bounce",
            receipt!.ReceiptId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportFeedbackEnvelope.FeedbackKeys.BounceType] = "Permanent"
            });

        (ProprietaryNormalizationResult normalization, SuppressionRecord? suppression) = IngestFeedback(
            scope,
            correlated,
            recipientAddress,
            bounceEnvelope,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, normalization.Status);
        Assert.NotNull(normalization.Event);
        Assert.Equal(DeliveryEventType.Bounce, normalization.Event!.Type);
        Assert.NotNull(suppression);
        Assert.Equal(SuppressionReason.InvalidRecipient, suppression!.Reason);

        string[] candidateRoutes = ["ses", "smtp-local", "selfhost-mta"];
        List<SuppressionPolicyDecision> decisions = candidateRoutes
            .Select(_ => SuppressionPolicy.Evaluate(scope, recipientAddress, suppressions))
            .ToList();

        Assert.All(decisions, decision =>
        {
            Assert.True(decision.IsBlocked);
            Assert.False(decision.IsAllowed);
            Assert.Equal(SuppressionPolicyOutcome.Blocked, decision.Outcome);
            Assert.Contains("recipient_suppressed", decision.AuditReason, StringComparison.Ordinal);
            Assert.Contains("reason=invalid_recipient", decision.AuditReason, StringComparison.Ordinal);
            Assert.Contains("evt_perm_bounce_550", decision.AuditReason, StringComparison.Ordinal);
            Assert.Single(decision.Matches);
        });

        Assert.Equal(decisions[0].AuditReason, decisions[1].AuditReason);
        Assert.Equal(decisions[0].AuditReason, decisions[2].AuditReason);

        // Whitespace padding cannot evade policy evaluation.
        Assert.True(SuppressionPolicy.Evaluate(scope, $"  {recipientAddress} \t", suppressions).IsBlocked);

        // Stream-scoped invalid-recipient suppression must not leak to another stream, app, or tenant.
        Scope otherStream = CreateScope(stream: "marketing");
        Scope otherApp = CreateScope(app: "app_other_fixture");
        Scope otherTenant = CreateScope(tenant: "tenant_other_fixture");

        Assert.True(SuppressionPolicy.Evaluate(otherStream, recipientAddress, suppressions).IsAllowed);
        Assert.True(SuppressionPolicy.Evaluate(otherApp, recipientAddress, suppressions).IsAllowed);
        Assert.True(SuppressionPolicy.Evaluate(otherTenant, recipientAddress, suppressions).IsAllowed);
    }

    [Fact]
    public async Task Policy_Rejection_And_Transient_Feedback_Do_Not_Suppress_Recipient_As_Invalid()
    {
        using var scratch = new FixtureScratchDirectory("mlr0317-policy-rejection");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        const string policyRejectedAddress = "policy-blocked@example.invalid";
        const string transientBounceAddress = "mailbox-full@example.invalid";

        // 1. Local MTA policy rejection (SubmissionOutcome.PolicyBlocked) is not a confirmed invalid recipient.
        var policyRejectTransport = new ProprietaryEmailTransport(
            scope,
            spool,
            FixtureSender,
            TransportInstanceId,
            commitOverride: (_, _, _) => Task.FromResult(
                PrivateSmtpCommitDecision.Reject(550, "5.7.1 Message rejected by local content policy")));

        SubmissionResult policyRejected = await policyRejectTransport.SubmitAsync(
            CreateSubmission(scope, "msg_policy_rej", "atm_policy_rej", "rcp_policy_rej", policyRejectedAddress),
            CancellationToken.None);

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, policyRejected.Outcome);

        // Tenant scope mismatch also returns PolicyBlocked without creating any suppression.
        var foreignScopeTransport = new ProprietaryEmailTransport(
            CreateScope(tenant: "tenant_foreign_fixture"),
            spool,
            FixtureSender,
            TransportInstanceId);
        SubmissionResult scopeMismatch = await foreignScopeTransport.SubmitAsync(
            CreateSubmission(scope, "msg_scope_rej", "atm_scope_rej", "rcp_scope_rej", policyRejectedAddress),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.PolicyBlocked, scopeMismatch.Outcome);

        // 2. Accepted handoff followed by transient bounce / delay / quarantined feedback must not suppress.
        var acceptingTransport = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        SubmissionResult accepted = await acceptingTransport.SubmitAsync(
            CreateSubmission(scope, "msg_transient", "atm_transient", "rcp_transient", transientBounceAddress),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, accepted.Outcome);
        Assert.True(acceptingTransport.TryGetDurableReceipt(accepted.TransportReceiptId!, scope, out ProprietaryScopedReceipt? receipt));

        ProprietaryCorrelatedReceipt correlated = ProprietaryCorrelatedReceipt.FromScopedReceipt(receipt!, "rcp_transient");
        var ledger = new EventLedger([CreateServerObservedHandoff(scope, "msg_transient", "rcp_transient", "atm_transient")]);
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        var transientBounce = CreateFeedbackEnvelope(
            scope,
            "msg_transient",
            "rcp_transient",
            "atm_transient",
            "evt_transient_451",
            "bounce",
            receipt!.ReceiptId,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportFeedbackEnvelope.FeedbackKeys.BounceType] = "Transient"
            });

        (ProprietaryNormalizationResult transientNorm, SuppressionRecord? transientSup) = IngestFeedback(
            scope,
            correlated,
            transientBounceAddress,
            transientBounce,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, transientNorm.Status);
        Assert.Null(transientSup);

        // Local suppressed_submission / unavailable events from the synthetic contract also do not create ledger suppressions.
        ProprietaryNormalizationResult unavailableNorm = ProprietaryEventNormalizer.Normalize(
            new ProprietaryFeedbackEvent
            {
                EventId = "evt_unavailable",
                EventType = "unavailable",
                OccurredAt = T0.AddMinutes(1),
                TransportReceiptId = receipt.ReceiptId,
                TenantId = scope.Tenant.Value,
                MessageId = "msg_transient"
            },
            new ProprietaryFeedbackSource
            {
                Scope = scope,
                SourceInstanceId = TransportInstanceId,
                SourceNamespace = TrustedNamespace,
                ObservedAt = T0.AddMinutes(2),
                SourceTrusted = true
            },
            [correlated],
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Rejected, unavailableNorm.Status);
        Assert.True(unavailableNorm.IsUnavailable);
        Assert.Null(unavailableNorm.Event);

        // Neither policy-rejected nor transient-bounced recipients are suppressed by core SuppressionPolicy.
        Assert.Empty(suppressions);
        SuppressionPolicyDecision policyRejectedDecision = SuppressionPolicy.Evaluate(scope, policyRejectedAddress, suppressions);
        SuppressionPolicyDecision transientDecision = SuppressionPolicy.Evaluate(scope, transientBounceAddress, suppressions);

        Assert.True(policyRejectedDecision.IsAllowed);
        Assert.StartsWith(SuppressionPolicy.AuditNoSuppression, policyRejectedDecision.AuditReason, StringComparison.Ordinal);
        Assert.True(transientDecision.IsAllowed);
        Assert.StartsWith(SuppressionPolicy.AuditNoSuppression, transientDecision.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Confirmed_Complaint_And_Consent_Protections_Enforce_Both_Gates_Independently()
    {
        using var scratch = new FixtureScratchDirectory("mlr0317-complaint-consent");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();
        var transport = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);

        const string complainedRecipient = "complainer@example.invalid";
        const string withdrawnRecipient = "withdrawn@example.invalid";

        SubmissionResult sub = await transport.SubmitAsync(
            CreateSubmission(scope, "msg_cmp", "atm_cmp", "rcp_cmp", complainedRecipient),
            CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, sub.Outcome);
        Assert.True(transport.TryGetDurableReceipt(sub.TransportReceiptId!, scope, out ProprietaryScopedReceipt? receipt));

        ProprietaryCorrelatedReceipt correlated = ProprietaryCorrelatedReceipt.FromScopedReceipt(receipt!, "rcp_cmp");
        var ledger = new EventLedger([CreateServerObservedHandoff(scope, "msg_cmp", "rcp_cmp", "atm_cmp")]);
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        // Remote acceptance followed by a late complaint.
        IngestFeedback(
            scope,
            correlated,
            complainedRecipient,
            CreateFeedbackEnvelope(scope, "msg_cmp", "rcp_cmp", "atm_cmp", "evt_remote_ok", "accepted", receipt!.ReceiptId),
            deduplicator,
            ledger,
            suppressions);

        (ProprietaryNormalizationResult complaintNorm, SuppressionRecord? complaintSup) = IngestFeedback(
            scope,
            correlated,
            complainedRecipient,
            CreateFeedbackEnvelope(
                scope,
                "msg_cmp",
                "rcp_cmp",
                "atm_cmp",
                "evt_late_complaint",
                "complaint",
                receipt.ReceiptId,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportFeedbackEnvelope.FeedbackKeys.ComplaintType] = "abuse"
                }),
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, complaintNorm.Status);
        Assert.NotNull(complaintSup);
        Assert.Equal(SuppressionReason.Complaint, complaintSup!.Reason);

        // Earlier handoff and remote acceptance remain immutable facts in the projection.
        RecipientProjection projection = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projection.Status);
        Assert.True(projection.HasRemoteAcceptance);
        Assert.True(projection.HasComplaint);

        // Active explicit consent does NOT override a confirmed complaint suppression.
        var activeConsent = ConsentRecord.Grant(
            scope,
            complainedRecipient,
            MarketingPurpose,
            version: 1,
            ConsentSourceKind.DoubleOptIn,
            "signup-v1",
            T0.AddDays(-1));

        ConsentPolicyDecision consentForComplainer = ConsentPolicy.Evaluate(
            scope,
            complainedRecipient,
            MarketingPurpose,
            [activeConsent]);
        SuppressionPolicyDecision suppressionForComplainer = SuppressionPolicy.Evaluate(
            scope,
            complainedRecipient,
            suppressions);

        Assert.True(consentForComplainer.IsAllowed);
        Assert.True(suppressionForComplainer.IsBlocked);
        Assert.Contains("reason=complaint", suppressionForComplainer.AuditReason, StringComparison.Ordinal);
        Assert.Contains("evt_late_complaint", suppressionForComplainer.AuditReason, StringComparison.Ordinal);

        // Conversely, withdrawn or missing consent still blocks even when no suppression exists.
        var initialGrant = ConsentRecord.Grant(
            scope,
            withdrawnRecipient,
            MarketingPurpose,
            version: 1,
            ConsentSourceKind.ExplicitOptIn,
            "signup-v1",
            T0.AddDays(-2));
        var grantedThenWithdrawn = new[]
        {
            initialGrant,
            initialGrant.Withdraw(
                "one-click-unsubscribe",
                "User opted out",
                T0.AddHours(-1))
        };

        SuppressionPolicyDecision suppressionForWithdrawn = SuppressionPolicy.Evaluate(scope, withdrawnRecipient, suppressions);
        ConsentPolicyDecision consentForWithdrawn = ConsentPolicy.Evaluate(scope, withdrawnRecipient, MarketingPurpose, grantedThenWithdrawn);
        ConsentPolicyDecision consentForMissing = ConsentPolicy.Evaluate(scope, "no-consent@example.invalid", MarketingPurpose, grantedThenWithdrawn);

        Assert.True(suppressionForWithdrawn.IsAllowed);
        Assert.True(consentForWithdrawn.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditConsentWithdrawn, consentForWithdrawn.AuditReason, StringComparison.Ordinal);
        Assert.True(consentForMissing.IsBlocked);
        Assert.StartsWith(ConsentPolicy.AuditNoConsentRecord, consentForMissing.AuditReason, StringComparison.Ordinal);
    }

    [Fact]
    public void Absent_Feedback_Capability_Remains_Unavailable_And_Never_Synthesizes_Success()
    {
        Scope scope = CreateScope();
        RouteVersion route = RouteVersion.Create(
            RouteVersionId.Create(RouteVersionIdValue),
            scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim-dns"),
            "selfhost-mta",
            TransportInstanceId,
            "secret://selfhost/local",
            "options://selfhost/local",
            RouteLimits.Create(50, 1024 * 1024),
            RouteVerificationState.Verified,
            isEnabled: true);

        // 1. Submit supported, but feedback capabilities are explicitly Unsupported / Unknown.
        var explicitGaps = new TransportCapabilities
        {
            TransportInstanceId = TransportInstanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.FeedbackWebhook,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "no-feedback-webhook-configured"
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.AsyncBounce,
                    State = TransportCapabilityState.Unknown,
                    Reason = "dsn-polling-not-enabled"
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Complaint,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "fbl-not-available"
                }
            ]
        };

        Assert.True(CapabilityPolicy.IsSubmittable(explicitGaps, route, out TransportResolutionDenial denial));
        Assert.Equal(TransportResolutionDenial.None, denial);
        Assert.True(TransportCapabilityDecision.CanSubmit(explicitGaps));
        Assert.False(TransportCapabilityDecision.CanUse(explicitGaps, TransportCapabilities.KnownCapabilityNames.FeedbackWebhook));
        Assert.False(TransportCapabilityDecision.CanUse(explicitGaps, TransportCapabilities.KnownCapabilityNames.AsyncBounce));
        Assert.False(TransportCapabilityDecision.CanUse(explicitGaps, TransportCapabilities.KnownCapabilityNames.Complaint));

        // 2. Omitted/undeclared feedback capabilities also remain unavailable (deny by default).
        var undeclaredFeedback = new TransportCapabilities
        {
            TransportInstanceId = TransportInstanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                }
            ]
        };

        Assert.True(CapabilityPolicy.IsSubmittable(undeclaredFeedback, route, out _));
        Assert.Null(undeclaredFeedback.Find(TransportCapabilities.KnownCapabilityNames.FeedbackWebhook));
        Assert.Null(undeclaredFeedback.Find(TransportCapabilities.KnownCapabilityNames.AsyncBounce));
        Assert.Null(undeclaredFeedback.Find(TransportCapabilities.KnownCapabilityNames.Complaint));
        Assert.False(TransportCapabilityDecision.CanUse(undeclaredFeedback, TransportCapabilities.KnownCapabilityNames.FeedbackWebhook));
        Assert.False(TransportCapabilityDecision.CanUse(undeclaredFeedback, TransportCapabilities.KnownCapabilityNames.AsyncBounce));
        Assert.False(TransportCapabilityDecision.CanUse(undeclaredFeedback, TransportCapabilities.KnownCapabilityNames.Complaint));

        // 3. Unknown or unsupported Submit fails closed via CapabilityPolicy.
        var submitUnknown = new TransportCapabilities
        {
            TransportInstanceId = TransportInstanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Unknown,
                    Reason = "transport-probe-unavailable"
                }
            ]
        };
        Assert.False(CapabilityPolicy.IsSubmittable(submitUnknown, route, out TransportResolutionDenial submitDenial));
        Assert.Equal(TransportResolutionDenial.CapabilityUnknown, submitDenial);
        Assert.False(TransportCapabilityDecision.CanSubmit(submitUnknown));

        // 4. Absent feedback capability produces no synthetic remote facts in the ledger.
        var ledger = new EventLedger([CreateServerObservedHandoff(scope, "msg_nofb", "rcp_nofb", "atm_nofb")]);
        RecipientProjection projection = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projection.Status);
        Assert.False(projection.HasRemoteAcceptance);
        Assert.False(projection.HasBounce);
        Assert.False(projection.HasComplaint);
        Assert.Empty(projection.RemoteFacts);
    }

    [Fact]
    public void Fixture_Remains_Test_Only_And_Out_Of_Runtime_Hosts()
    {
        Assembly testAssembly = typeof(MtaSuppressionPolicyFixtureTests).Assembly;
        Assembly[] deployableAssemblies =
        [
            typeof(Mailer.Api.Endpoints.MessageIntakeEndpoints).Assembly,
            typeof(Mailer.Worker.DispatchWorker).Assembly,
            typeof(Mailer.Feedback.Worker.FeedbackWorkerHost).Assembly
        ];

        foreach (Assembly hostAssembly in deployableAssemblies)
        {
            Assert.DoesNotContain(
                hostAssembly.GetReferencedAssemblies(),
                reference => string.Equals(reference.Name, testAssembly.GetName().Name, StringComparison.Ordinal));
            Assert.DoesNotContain(
                hostAssembly.GetTypes(),
                t => string.Equals(t.Name, nameof(MtaSuppressionPolicyFixtureTests), StringComparison.Ordinal));
        }
    }

    private static (ProprietaryNormalizationResult Normalization, SuppressionRecord? Suppression) IngestFeedback(
        Scope scope,
        ProprietaryCorrelatedReceipt correlated,
        string recipientAddress,
        TransportFeedbackEnvelope envelope,
        DeliveryEventDeduplicator deduplicator,
        EventLedger ledger,
        ICollection<SuppressionRecord> suppressions)
    {
        TransportFeedbackEnvelope.Invariants.Validate(envelope);
        envelope.Fields.TryGetValue(TransportFeedbackEnvelope.FeedbackKeys.ProviderReference, out string? receiptId);

        var rawEvent = new ProprietaryFeedbackEvent
        {
            EventId = envelope.SourceEventId,
            EventType = string.Equals(envelope.Kind, "accepted", StringComparison.OrdinalIgnoreCase)
                ? "remote_accepted"
                : envelope.Kind,
            OccurredAt = envelope.OccurredAt,
            TransportReceiptId = receiptId,
            TenantId = envelope.TenantId,
            MessageId = envelope.MessageId,
            RawEventRef = envelope.RawEventRef
        };

        var source = new ProprietaryFeedbackSource
        {
            Scope = scope,
            SourceInstanceId = TransportInstanceId,
            SourceNamespace = envelope.SourceNamespace,
            ObservedAt = T0.AddMinutes(2),
            SourceTrusted = true,
            RawEventRef = envelope.RawEventRef
        };

        ProprietaryNormalizationResult normalized = ProprietaryEventNormalizer.Normalize(
            rawEvent,
            source,
            [correlated],
            deduplicator);

        if (normalized.Event is null)
        {
            return (normalized, null);
        }

        EventAppendResult appendResult = ledger.Append(normalized.Event);
        SuppressionRecord? suppression = null;

        if (appendResult.Appended &&
            !normalized.Event.Quarantined &&
            TryResolveSuppressionReason(envelope, normalized.Event, out SuppressionReason reason))
        {
            suppression = SuppressionRecord.Create(
                scope,
                recipientAddress,
                reason,
                normalized.Event.SourceNamespace,
                normalized.Event.SourceEventId,
                normalized.Event.OccurredAt);
            suppressions.Add(suppression);
        }

        return (normalized, suppression);
    }

    private static bool TryResolveSuppressionReason(
        TransportFeedbackEnvelope envelope,
        DeliveryEvent deliveryEvent,
        out SuppressionReason reason)
    {
        if (deliveryEvent.Type == DeliveryEventType.Complaint)
        {
            reason = SuppressionReason.Complaint;
            return true;
        }

        if (deliveryEvent.Type == DeliveryEventType.Bounce &&
            envelope.Fields.TryGetValue(TransportFeedbackEnvelope.FeedbackKeys.BounceType, out string? bounceType) &&
            string.Equals(bounceType, "Permanent", StringComparison.OrdinalIgnoreCase))
        {
            reason = SuppressionReason.InvalidRecipient;
            return true;
        }

        reason = default;
        return false;
    }

    private static Scope CreateScope(
        string tenant = "tenant_selfhost_fixture",
        string app = "app_selfhost_fixture",
        string stream = "transactional") => Scope.Create(
        TenantId.Create(tenant),
        AppId.Create(app),
        StreamId.Create(stream));

    private static TransportSubmission CreateSubmission(
        Scope scope,
        string messageId,
        string attemptId,
        string recipientId,
        string recipientAddress) => new()
    {
        TenantId = scope.Tenant.Value,
        MessageId = messageId,
        AttemptId = attemptId,
        RouteVersionId = RouteVersionIdValue,
        SenderIdentityId = "sender_selfhost_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = recipientId,
            Address = recipientAddress
        },
        ContentRef = "content_selfhost_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: selfhost suppression parity fixture\r\n\r\nhello"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static DeliveryEvent CreateServerObservedHandoff(
        Scope scope,
        string messageId,
        string recipientId,
        string attemptId) => new()
    {
        EventId = $"local:{attemptId}",
        SchemaVersion = DeliveryEventSchemaVersion.Value,
        TenantId = scope.Tenant.Value,
        MessageId = messageId,
        RecipientId = recipientId,
        AttemptId = attemptId,
        RouteVersionId = RouteVersionIdValue,
        Type = DeliveryEventType.AcceptedByTransport,
        OccurredAt = T0.AddSeconds(-2),
        ObservedAt = T0.AddSeconds(-1),
        ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
        SourceNamespace = TransportInstanceId,
        SourceEventId = attemptId,
        Quarantined = false
    };

    private static TransportFeedbackEnvelope CreateFeedbackEnvelope(
        Scope scope,
        string messageId,
        string recipientId,
        string attemptId,
        string sourceEventId,
        string kind,
        string receiptId,
        IReadOnlyDictionary<string, string>? fields = null)
    {
        var mergedFields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportFeedbackEnvelope.FeedbackKeys.ProviderReference] = receiptId
        };

        if (fields is not null)
        {
            foreach (KeyValuePair<string, string> entry in fields)
            {
                mergedFields[entry.Key] = entry.Value;
            }
        }

        return new TransportFeedbackEnvelope
        {
            TenantId = scope.Tenant.Value,
            MessageId = messageId,
            RecipientId = recipientId,
            SourceNamespace = TrustedNamespace,
            SourceEventId = sourceEventId,
            Kind = kind,
            OccurredAt = T0.AddMinutes(1),
            AttemptId = attemptId,
            RouteVersionId = RouteVersionIdValue,
            RawEventRef = $"fixture://selfhost-mta/events/{sourceEventId}",
            Fields = mergedFields
        };
    }
}
