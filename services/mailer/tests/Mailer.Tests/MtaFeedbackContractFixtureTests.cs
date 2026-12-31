using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0316: Local companion for MLR-0228. Exercises existing neutral feedback ingestion
/// (<see cref="ITransportEventNormalizer"/>, <see cref="EventLedger"/>, <see cref="StatusProjector"/>,
/// and <see cref="SuppressionPolicy"/>) against a test-only trusted MTA feedback bridge using
/// synthetic scoped receipts and fake in-process delivery.
/// </summary>
public sealed class MtaFeedbackContractFixtureTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";
    private const string TransportInstanceId = ProprietaryEmailTransport.DefaultTransportInstanceId;
    private const string TrustedNamespace = "selfhost-mta:local-bridge-primary";
    private const string SecondaryNamespace = "selfhost-mta:local-bridge-secondary";
    private const string TrustedBridgeToken = "fixture-bridge-auth-token-v1";
    private const string RouteVersionId = "route_selfhost_v1";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse(
        "2026-12-31T12:00:00Z",
        null,
        System.Globalization.DateTimeStyles.RoundtripKind);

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
        RouteVersionId = RouteVersionId,
        SenderIdentityId = "sender_selfhost_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = recipientId,
            Address = recipientAddress
        },
        ContentRef = "content_selfhost_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: selfhost feedback fixture\r\n\r\nhello"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    private static DeliveryEvent CreateServerObservedHandoff(
        Scope scope,
        string messageId,
        string recipientId,
        string attemptId,
        DeliveryEventType outcomeType = DeliveryEventType.AcceptedByTransport) => new()
    {
        EventId = $"local:{attemptId}",
        SchemaVersion = DeliveryEventSchemaVersion.Value,
        TenantId = scope.Tenant.Value,
        MessageId = messageId,
        RecipientId = recipientId,
        AttemptId = attemptId,
        RouteVersionId = RouteVersionId,
        Type = outcomeType,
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
        string sourceNamespace = TrustedNamespace,
        string? receiptId = null,
        string routeVersionId = RouteVersionId,
        IReadOnlyDictionary<string, string>? fields = null)
    {
        var mergedFields = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fields is not null)
        {
            foreach (KeyValuePair<string, string> entry in fields)
            {
                mergedFields[entry.Key] = entry.Value;
            }
        }

        if (!string.IsNullOrWhiteSpace(receiptId) &&
            !mergedFields.ContainsKey(TransportFeedbackEnvelope.FeedbackKeys.ProviderReference))
        {
            mergedFields[TransportFeedbackEnvelope.FeedbackKeys.ProviderReference] = receiptId;
        }

        return new TransportFeedbackEnvelope
        {
            TenantId = scope.Tenant.Value,
            MessageId = messageId,
            RecipientId = recipientId,
            SourceNamespace = sourceNamespace,
            SourceEventId = sourceEventId,
            Kind = kind,
            OccurredAt = T0.AddMinutes(1),
            AttemptId = attemptId,
            RouteVersionId = routeVersionId,
            RawEventRef = $"fixture://selfhost-mta/events/{sourceEventId}",
            Fields = mergedFields
        };
    }

    [Fact]
    public async Task Correlated_Trusted_Bridge_Feedback_Ingests_Events_And_Applies_Scoped_Suppression_Only_On_Confirmed_Bounce_Or_Complaint()
    {
        using var scratch = new FixtureScratchDirectory("mlr0316-e2e");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();
        Scope otherTenantScope = CreateScope(tenant: "tenant_other_fixture");

        var transport = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);

        const string acceptedRecipientAddr = "accepted@example.invalid";
        const string delayedRecipientAddr = "delayed@example.invalid";
        const string bouncedRecipientAddr = "bounced@example.invalid";
        const string complainedRecipientAddr = "complained@example.invalid";

        SubmissionResult acceptedSub = await transport.SubmitAsync(
            CreateSubmission(scope, "msg_1", "atm_1", "rcp_1", acceptedRecipientAddr),
            CancellationToken.None);
        SubmissionResult delayedSub = await transport.SubmitAsync(
            CreateSubmission(scope, "msg_2", "atm_2", "rcp_2", delayedRecipientAddr),
            CancellationToken.None);
        SubmissionResult bouncedSub = await transport.SubmitAsync(
            CreateSubmission(scope, "msg_3", "atm_3", "rcp_3", bouncedRecipientAddr),
            CancellationToken.None);
        SubmissionResult complainedSub = await transport.SubmitAsync(
            CreateSubmission(scope, "msg_4", "atm_4", "rcp_4", complainedRecipientAddr),
            CancellationToken.None);

        Assert.All([acceptedSub, delayedSub, bouncedSub, complainedSub],
            r => Assert.Equal(SubmissionOutcome.AcceptedByTransport, r.Outcome));

        Assert.True(transport.TryGetDurableReceipt(acceptedSub.TransportReceiptId!, scope, out ProprietaryScopedReceipt? r1));
        Assert.True(transport.TryGetDurableReceipt(delayedSub.TransportReceiptId!, scope, out ProprietaryScopedReceipt? r2));
        Assert.True(transport.TryGetDurableReceipt(bouncedSub.TransportReceiptId!, scope, out ProprietaryScopedReceipt? r3));
        Assert.True(transport.TryGetDurableReceipt(complainedSub.TransportReceiptId!, scope, out ProprietaryScopedReceipt? r4));

        var bridge = new TrustedMtaFeedbackBridge(
            expectedScope: scope,
            trustedNamespaces: [TrustedNamespace],
            expectedAuthToken: TrustedBridgeToken,
            correlatedReceipts:
            [
                ProprietaryCorrelatedReceipt.FromScopedReceipt(r1!, "rcp_1"),
                ProprietaryCorrelatedReceipt.FromScopedReceipt(r2!, "rcp_2"),
                ProprietaryCorrelatedReceipt.FromScopedReceipt(r3!, "rcp_3"),
                ProprietaryCorrelatedReceipt.FromScopedReceipt(r4!, "rcp_4")
            ],
            recipientAddressesById: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rcp_1"] = acceptedRecipientAddr,
                ["rcp_2"] = delayedRecipientAddr,
                ["rcp_3"] = bouncedRecipientAddr,
                ["rcp_4"] = complainedRecipientAddr
            },
            observedAt: T0.AddMinutes(2));

        var ledger = new EventLedger(
        [
            CreateServerObservedHandoff(scope, "msg_1", "rcp_1", "atm_1"),
            CreateServerObservedHandoff(scope, "msg_2", "rcp_2", "atm_2"),
            CreateServerObservedHandoff(scope, "msg_3", "rcp_3", "atm_3"),
            CreateServerObservedHandoff(scope, "msg_4", "rcp_4", "atm_4")
        ]);

        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        BridgeIngestionOutcome acceptedOutcome = bridge.Ingest(
            CreateFeedbackEnvelope(scope, "msg_1", "rcp_1", "atm_1", "evt_remote_ok", "accepted", receiptId: r1!.ReceiptId),
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);
        BridgeIngestionOutcome delayedOutcome = bridge.Ingest(
            CreateFeedbackEnvelope(scope, "msg_2", "rcp_2", "atm_2", "evt_delay", "delay", receiptId: r2!.ReceiptId),
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);
        BridgeIngestionOutcome bouncedOutcome = bridge.Ingest(
            CreateFeedbackEnvelope(
                scope,
                "msg_3",
                "rcp_3",
                "atm_3",
                "evt_perm_bounce",
                "bounce",
                receiptId: r3!.ReceiptId,
                fields: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportFeedbackEnvelope.FeedbackKeys.BounceType] = "Permanent"
                }),
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);
        BridgeIngestionOutcome complainedOutcome = bridge.Ingest(
            CreateFeedbackEnvelope(
                scope,
                "msg_4",
                "rcp_4",
                "atm_4",
                "evt_complaint",
                "complaint",
                receiptId: r4!.ReceiptId,
                fields: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportFeedbackEnvelope.FeedbackKeys.ComplaintType] = "abuse"
                }),
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);

        Assert.All([acceptedOutcome, delayedOutcome, bouncedOutcome, complainedOutcome], o =>
        {
            Assert.Equal(TransportNormalizationStatus.Normalized, o.Normalization.Status);
            Assert.True(o.LedgerAppend?.Appended);
            Assert.Equal(DeliveryProvenanceClass.TransportRemote, o.Normalization.Event!.ProvenanceClass);
            Assert.False(o.Normalization.Event.Quarantined);
        });

        Assert.Null(acceptedOutcome.Suppression);
        Assert.Null(delayedOutcome.Suppression);
        Assert.NotNull(bouncedOutcome.Suppression);
        Assert.NotNull(complainedOutcome.Suppression);
        Assert.Equal(SuppressionReason.InvalidRecipient, bouncedOutcome.Suppression!.Reason);
        Assert.Equal(SuppressionReason.Complaint, complainedOutcome.Suppression!.Reason);

        Assert.Equal(8, ledger.AppliedCount);
        Assert.Equal(0, ledger.QuarantinedCount);
        Assert.Equal(2, suppressions.Count);

        // Confirmed bounce/complaint block future sends in the exact scope, without leaking across tenants.
        Assert.True(SuppressionPolicy.Evaluate(scope, acceptedRecipientAddr, suppressions).IsAllowed);
        Assert.True(SuppressionPolicy.Evaluate(scope, delayedRecipientAddr, suppressions).IsAllowed);
        Assert.True(SuppressionPolicy.Evaluate(scope, bouncedRecipientAddr, suppressions).IsBlocked);
        Assert.True(SuppressionPolicy.Evaluate(scope, complainedRecipientAddr, suppressions).IsBlocked);
        Assert.True(SuppressionPolicy.Evaluate(otherTenantScope, bouncedRecipientAddr, suppressions).IsAllowed);
        Assert.True(SuppressionPolicy.Evaluate(otherTenantScope, complainedRecipientAddr, suppressions).IsAllowed);

        MessageProjection msg1Projection = StatusProjector.Project(ledger.Snapshot().Where(e => e.MessageId == "msg_1").ToArray());
        RecipientProjection rcp1 = Assert.Single(msg1Projection.Recipients);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, rcp1.Status);
        Assert.True(rcp1.HasRemoteAcceptance);
        Assert.False(rcp1.HasQuarantine);
    }

    [Fact]
    public void Missing_Or_Unknown_Source_Namespace_Is_Rejected_Or_Quarantined_Without_Event_Or_Suppression()
    {
        Scope scope = CreateScope();
        TrustedMtaFeedbackBridge bridge = CreateDefaultBridge(scope, out ProprietaryCorrelatedReceipt receipt);
        var ledger = new EventLedger();
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        // Blank source namespace fails neutral envelope invariants and is rejected.
        TransportFeedbackEnvelope blankNamespace = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_blank_ns",
            "complaint",
            sourceNamespace: "   ",
            receiptId: receipt.TransportReceiptId);

        BridgeIngestionOutcome blankOutcome = bridge.Ingest(
            blankNamespace,
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Rejected, blankOutcome.Normalization.Status);
        Assert.Null(blankOutcome.Normalization.Event);
        Assert.Null(blankOutcome.Suppression);
        Assert.Equal(0, ledger.Count);
        Assert.Empty(suppressions);

        // Unknown/unregistered source namespace is quarantined, never applied, and never suppresses.
        TransportFeedbackEnvelope unknownNamespace = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_unknown_ns",
            "complaint",
            sourceNamespace: "selfhost-mta:unregistered-instance",
            receiptId: receipt.TransportReceiptId);

        BridgeIngestionOutcome unknownOutcome = bridge.Ingest(
            unknownNamespace,
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownOutcome.Normalization.Status);
        Assert.NotNull(unknownOutcome.Normalization.Event);
        Assert.True(unknownOutcome.Normalization.Event!.Quarantined);
        Assert.Equal(DeliveryQuarantineReasons.UnknownSourceNamespace, unknownOutcome.Normalization.Event.QuarantineReason);
        Assert.Null(unknownOutcome.Normalization.Event.AttemptId);
        Assert.True(unknownOutcome.LedgerAppend?.Appended);
        Assert.Null(unknownOutcome.Suppression);
        Assert.Equal(0, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Empty(suppressions);
        Assert.True(SuppressionPolicy.Evaluate(scope, "target@example.invalid", suppressions).IsAllowed);
    }

    [Fact]
    public void Mismatched_Or_Missing_Attempt_Receipt_Or_Scope_Quarantines_Without_Applied_Event_Or_Suppression()
    {
        Scope scope = CreateScope();
        TrustedMtaFeedbackBridge bridge = CreateDefaultBridge(scope, out ProprietaryCorrelatedReceipt receipt);
        var ledger = new EventLedger();
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        var invalidCases = new (string CaseName, TransportFeedbackEnvelope Envelope)[]
        {
            (
                "missing_receipt_ref",
                CreateFeedbackEnvelope(
                    scope,
                    receipt.MessageId,
                    receipt.RecipientId,
                    receipt.AttemptId!,
                    "evt_missing_rcpt",
                    "bounce",
                    receiptId: null)
            ),
            (
                "unknown_receipt_ref",
                CreateFeedbackEnvelope(
                    scope,
                    receipt.MessageId,
                    receipt.RecipientId,
                    receipt.AttemptId!,
                    "evt_unknown_rcpt",
                    "bounce",
                    receiptId: "pmta_nonexistent_receipt")
            ),
            (
                "mismatched_attempt_id",
                CreateFeedbackEnvelope(
                    scope,
                    receipt.MessageId,
                    receipt.RecipientId,
                    "atm_wrong",
                    "evt_wrong_attempt",
                    "complaint",
                    receiptId: receipt.TransportReceiptId)
            ),
            (
                "missing_attempt_id",
                CreateFeedbackEnvelope(
                    scope,
                    receipt.MessageId,
                    receipt.RecipientId,
                    attemptId: null!,
                    "evt_missing_attempt",
                    "complaint",
                    receiptId: receipt.TransportReceiptId)
            ),
            (
                "mismatched_tenant_scope",
                CreateFeedbackEnvelope(
                    CreateScope(tenant: "tenant_foreign_fixture"),
                    receipt.MessageId,
                    receipt.RecipientId,
                    receipt.AttemptId!,
                    "evt_wrong_tenant",
                    "complaint",
                    receiptId: receipt.TransportReceiptId)
            ),
            (
                "mismatched_message_id",
                CreateFeedbackEnvelope(
                    scope,
                    "msg_wrong",
                    receipt.RecipientId,
                    receipt.AttemptId!,
                    "evt_wrong_message",
                    "bounce",
                    receiptId: receipt.TransportReceiptId)
            ),
            (
                "mismatched_route_version",
                CreateFeedbackEnvelope(
                    scope,
                    receipt.MessageId,
                    receipt.RecipientId,
                    receipt.AttemptId!,
                    "evt_wrong_route",
                    "bounce",
                    receiptId: receipt.TransportReceiptId,
                    routeVersionId: "route_other_v99")
            )
        };

        foreach ((string _, TransportFeedbackEnvelope envelope) in invalidCases)
        {
            BridgeIngestionOutcome outcome = bridge.Ingest(
                envelope,
                TrustedBridgeToken,
                deduplicator,
                ledger,
                suppressions);

            Assert.Equal(TransportNormalizationStatus.Quarantined, outcome.Normalization.Status);
            Assert.NotNull(outcome.Normalization.Event);
            Assert.True(outcome.Normalization.Event!.Quarantined);
            Assert.Equal(DeliveryQuarantineReasons.UnmatchedCorrelation, outcome.Normalization.Event.QuarantineReason);
            Assert.Null(outcome.Normalization.Event.AttemptId);
            Assert.True(outcome.LedgerAppend?.Appended);
            Assert.Null(outcome.Suppression);
        }

        Assert.Equal(0, ledger.AppliedCount);
        Assert.Equal(invalidCases.Length, ledger.QuarantinedCount);
        Assert.Empty(suppressions);
        Assert.True(SuppressionPolicy.Evaluate(scope, "target@example.invalid", suppressions).IsAllowed);
    }

    [Fact]
    public void Unauthenticated_Or_Forged_Fact_Cannot_Produce_Applied_Event_Or_Suppression_And_Remote_Cannot_Overwrite_Server_Outcome()
    {
        Scope scope = CreateScope();
        TrustedMtaFeedbackBridge bridge = CreateDefaultBridge(scope, out ProprietaryCorrelatedReceipt receipt);
        var ledger = new EventLedger(
        [
            CreateServerObservedHandoff(
                scope,
                receipt.MessageId,
                receipt.RecipientId,
                receipt.AttemptId!,
                DeliveryEventType.Unknown)
        ]);
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        // 1. Unauthenticated / forged bridge token must be quarantined and cannot suppress.
        TransportFeedbackEnvelope forgedComplaint = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_forged_complaint",
            "complaint",
            receiptId: receipt.TransportReceiptId);

        BridgeIngestionOutcome forgedOutcome = bridge.Ingest(
            forgedComplaint,
            authToken: "forged-token",
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Quarantined, forgedOutcome.Normalization.Status);
        Assert.True(forgedOutcome.Normalization.Event!.Quarantined);
        Assert.Equal("unauthenticated_bridge_source", forgedOutcome.Normalization.Event.QuarantineReason);
        Assert.Null(forgedOutcome.Suppression);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Empty(suppressions);

        // 2. Authenticated TransportRemote acceptance must not overwrite ServerObserved Unknown outcome.
        TransportFeedbackEnvelope remoteAccepted = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_remote_accepted_after_unknown",
            "accepted",
            receiptId: receipt.TransportReceiptId);

        BridgeIngestionOutcome remoteOutcome = bridge.Ingest(
            remoteAccepted,
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, remoteOutcome.Normalization.Status);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, remoteOutcome.Normalization.Event!.ProvenanceClass);
        Assert.True(remoteOutcome.LedgerAppend?.Appended);

        RecipientProjection projection = Assert.Single(StatusProjector.Project(ledger).Recipients);
        Assert.Equal(SendAttemptStatus.Unknown, projection.Status);
        Assert.True(projection.HasRemoteAcceptance);
        Assert.True(projection.HasQuarantine);
        Assert.Equal(new[] { "unauthenticated_bridge_source" }, projection.QuarantineReasons);
    }

    [Fact]
    public void Replay_And_Quarantine_Lanes_Are_Idempotent_And_Isolated_Per_Source_Namespace()
    {
        Scope scope = CreateScope();
        TrustedMtaFeedbackBridge bridge = CreateDefaultBridge(
            scope,
            out ProprietaryCorrelatedReceipt receipt,
            trustedNamespaces: [TrustedNamespace, SecondaryNamespace]);

        var ledger = new EventLedger();
        var deduplicator = new DeliveryEventDeduplicator();
        var suppressions = new List<SuppressionRecord>();

        TransportFeedbackEnvelope bounce = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_shared_source_id",
            "bounce",
            sourceNamespace: TrustedNamespace,
            receiptId: receipt.TransportReceiptId,
            fields: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [TransportFeedbackEnvelope.FeedbackKeys.BounceType] = "Permanent"
            });

        BridgeIngestionOutcome first = bridge.Ingest(bounce, TrustedBridgeToken, deduplicator, ledger, suppressions);
        BridgeIngestionOutcome replay = bridge.Ingest(bounce, TrustedBridgeToken, deduplicator, ledger, suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, first.Normalization.Status);
        Assert.True(first.LedgerAppend?.Appended);
        Assert.NotNull(first.Suppression);

        Assert.Equal(TransportNormalizationStatus.Duplicate, replay.Normalization.Status);
        Assert.Null(replay.Normalization.Event);
        Assert.Null(replay.Suppression);
        Assert.Equal(1, ledger.AppliedCount);
        Assert.Single(suppressions);

        // Same source event id in a secondary trusted namespace is a distinct applied fact.
        TransportFeedbackEnvelope secondary = bounce with { SourceNamespace = SecondaryNamespace };
        BridgeIngestionOutcome secondaryOutcome = bridge.Ingest(
            secondary,
            TrustedBridgeToken,
            deduplicator,
            ledger,
            suppressions);

        Assert.Equal(TransportNormalizationStatus.Normalized, secondaryOutcome.Normalization.Status);
        Assert.True(secondaryOutcome.LedgerAppend?.Appended);
        Assert.Equal(2, ledger.AppliedCount);

        // Quarantined replay with the same source identity dedupes in the quarantined lane and never promotes.
        TransportFeedbackEnvelope quarantined = CreateFeedbackEnvelope(
            scope,
            receipt.MessageId,
            receipt.RecipientId,
            receipt.AttemptId!,
            "evt_quarantined_replay",
            "complaint",
            sourceNamespace: TrustedNamespace,
            receiptId: "pmta_missing_receipt");

        BridgeIngestionOutcome q1 = bridge.Ingest(quarantined, TrustedBridgeToken, deduplicator, ledger, suppressions);
        BridgeIngestionOutcome q2 = bridge.Ingest(quarantined, TrustedBridgeToken, deduplicator, ledger, suppressions);

        Assert.Equal(TransportNormalizationStatus.Quarantined, q1.Normalization.Status);
        Assert.True(q1.LedgerAppend?.Appended);
        Assert.Equal(TransportNormalizationStatus.Quarantined, q2.Normalization.Status);
        Assert.True(q2.LedgerAppend?.Duplicate);
        Assert.Equal(2, ledger.AppliedCount);
        Assert.Equal(1, ledger.QuarantinedCount);
        Assert.Equal(2, suppressions.Count);
    }

    [Fact]
    public void Trusted_Bridge_Remains_Test_Only_And_Out_Of_Runtime_Hosts()
    {
        Assembly testAssembly = typeof(MtaFeedbackContractFixtureTests).Assembly;
        Assembly bridgeAssembly = typeof(TrustedMtaFeedbackBridge).Assembly;
        Assert.Equal(testAssembly, bridgeAssembly);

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
                t => string.Equals(t.Name, nameof(TrustedMtaFeedbackBridge), StringComparison.Ordinal));
        }
    }

    private static TrustedMtaFeedbackBridge CreateDefaultBridge(
        Scope scope,
        out ProprietaryCorrelatedReceipt receipt,
        IReadOnlyCollection<string>? trustedNamespaces = null)
    {
        const string messageId = "msg_fixture_001";
        const string recipientId = "rcp_fixture_001";
        const string attemptId = "atm_fixture_001";
        const string receiptId = "pmta_receipt_fixture_001";

        receipt = new ProprietaryCorrelatedReceipt
        {
            Scope = scope,
            TransportInstanceId = TransportInstanceId,
            TransportReceiptId = receiptId,
            MessageId = messageId,
            RecipientId = recipientId,
            AttemptId = attemptId,
            RouteVersionId = RouteVersionId
        };

        return new TrustedMtaFeedbackBridge(
            expectedScope: scope,
            trustedNamespaces: trustedNamespaces ?? [TrustedNamespace],
            expectedAuthToken: TrustedBridgeToken,
            correlatedReceipts: [receipt],
            recipientAddressesById: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [recipientId] = "target@example.invalid"
            },
            observedAt: T0.AddMinutes(2));
    }

    private sealed record BridgeIngestionOutcome(
        TransportNormalizationResult Normalization,
        EventAppendResult? LedgerAppend,
        SuppressionRecord? Suppression);

    /// <summary>
    /// Test-only trusted feedback bridge implementing <see cref="ITransportEventNormalizer"/>.
    /// Enforces bridge authentication, trusted source namespace, scoped attempt/receipt correlation,
    /// and <see cref="DeliveryProvenanceClass.TransportRemote"/> provenance before forwarding to
    /// <see cref="EventLedger"/> and <see cref="SuppressionRecord"/>.
    /// </summary>
    private sealed class TrustedMtaFeedbackBridge : ITransportEventNormalizer
    {
        private readonly Scope _expectedScope;
        private readonly HashSet<string> _trustedNamespaces;
        private readonly string _expectedAuthToken;
        private readonly IReadOnlyList<ProprietaryCorrelatedReceipt> _correlatedReceipts;
        private readonly IReadOnlyDictionary<string, string> _recipientAddressesById;
        private readonly DateTimeOffset _observedAt;

        public TrustedMtaFeedbackBridge(
            Scope expectedScope,
            IEnumerable<string> trustedNamespaces,
            string expectedAuthToken,
            IReadOnlyList<ProprietaryCorrelatedReceipt> correlatedReceipts,
            IReadOnlyDictionary<string, string> recipientAddressesById,
            DateTimeOffset observedAt)
        {
            _expectedScope = expectedScope;
            _trustedNamespaces = new HashSet<string>(trustedNamespaces, StringComparer.Ordinal);
            _expectedAuthToken = expectedAuthToken;
            _correlatedReceipts = correlatedReceipts;
            _recipientAddressesById = recipientAddressesById;
            _observedAt = observedAt;
        }

        public TransportNormalizationResult Normalize(TransportFeedbackEnvelope envelope) =>
            Normalize(envelope, authToken: _expectedAuthToken, deduplicator: null);

        public TransportNormalizationResult Normalize(
            TransportFeedbackEnvelope envelope,
            DeliveryEventDeduplicator ledger) =>
            Normalize(envelope, authToken: _expectedAuthToken, deduplicator: ledger);

        public BridgeIngestionOutcome Ingest(
            TransportFeedbackEnvelope envelope,
            string? authToken,
            DeliveryEventDeduplicator deduplicator,
            EventLedger ledger,
            ICollection<SuppressionRecord> suppressions)
        {
            TransportNormalizationResult normalized = Normalize(envelope, authToken, deduplicator);
            if (normalized.Event is null)
            {
                return new BridgeIngestionOutcome(normalized, null, null);
            }

            EventAppendResult appendResult = ledger.Append(normalized.Event);
            SuppressionRecord? suppression = null;

            if (appendResult.Appended &&
                !normalized.Event.Quarantined &&
                TryResolveSuppressionReason(envelope, normalized.Event, out SuppressionReason reason) &&
                _recipientAddressesById.TryGetValue(normalized.Event.RecipientId, out string? address))
            {
                suppression = SuppressionRecord.Create(
                    _expectedScope,
                    address,
                    reason,
                    normalized.Event.SourceNamespace,
                    normalized.Event.SourceEventId,
                    normalized.Event.OccurredAt);
                suppressions.Add(suppression);
            }

            return new BridgeIngestionOutcome(normalized, appendResult, suppression);
        }

        private TransportNormalizationResult Normalize(
            TransportFeedbackEnvelope envelope,
            string? authToken,
            DeliveryEventDeduplicator? deduplicator)
        {
            ArgumentNullException.ThrowIfNull(envelope);

            try
            {
                TransportFeedbackEnvelope.Invariants.Validate(envelope);
            }
            catch (ArgumentException ex)
            {
                return new TransportNormalizationResult
                {
                    Status = TransportNormalizationStatus.Rejected,
                    Reason = ex.Message
                };
            }

            bool authenticated = string.Equals(authToken, _expectedAuthToken, StringComparison.Ordinal);
            if (!authenticated)
            {
                return QuarantinedResult(
                    envelope,
                    "unauthenticated_bridge_source",
                    "Bridge authentication token is missing or invalid.");
            }

            if (!_trustedNamespaces.Contains(envelope.SourceNamespace))
            {
                return QuarantinedResult(
                    envelope,
                    DeliveryQuarantineReasons.UnknownSourceNamespace,
                    $"Source namespace '{envelope.SourceNamespace}' is not registered on the trusted bridge.");
            }

            envelope.Fields.TryGetValue(TransportFeedbackEnvelope.FeedbackKeys.ProviderReference, out string? receiptId);

            ProprietaryCorrelatedReceipt? match = _correlatedReceipts.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(receiptId) &&
                string.Equals(r.TransportReceiptId, receiptId, StringComparison.Ordinal) &&
                string.Equals(r.Scope.Tenant.Value, envelope.TenantId, StringComparison.Ordinal) &&
                string.Equals(r.Scope.Tenant.Value, _expectedScope.Tenant.Value, StringComparison.Ordinal) &&
                string.Equals(r.Scope.App.Value, _expectedScope.App.Value, StringComparison.Ordinal) &&
                string.Equals(r.Scope.Stream.Value, _expectedScope.Stream.Value, StringComparison.Ordinal) &&
                string.Equals(r.MessageId, envelope.MessageId, StringComparison.Ordinal) &&
                string.Equals(r.RecipientId, envelope.RecipientId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(envelope.AttemptId) &&
                string.Equals(r.AttemptId, envelope.AttemptId, StringComparison.Ordinal) &&
                string.Equals(r.RouteVersionId, envelope.RouteVersionId, StringComparison.Ordinal));

            if (match is null)
            {
                return QuarantinedResult(
                    envelope,
                    DeliveryQuarantineReasons.UnmatchedCorrelation,
                    "Feedback failed scoped attempt/receipt correlation.");
            }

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
                Scope = match.Scope,
                SourceInstanceId = match.TransportInstanceId,
                SourceNamespace = envelope.SourceNamespace,
                ObservedAt = _observedAt,
                SourceTrusted = true,
                RawEventRef = envelope.RawEventRef
            };

            ProprietaryNormalizationResult inner = ProprietaryEventNormalizer.Normalize(
                rawEvent,
                source,
                [match],
                deduplicator);

            return new TransportNormalizationResult
            {
                Status = inner.Status,
                Event = inner.Event,
                Reason = inner.Reason
            };
        }

        private TransportNormalizationResult QuarantinedResult(
            TransportFeedbackEnvelope envelope,
            string quarantineReason,
            string diagnostic)
        {
            return new TransportNormalizationResult
            {
                Status = TransportNormalizationStatus.Quarantined,
                Reason = diagnostic,
                Event = new DeliveryEvent
                {
                    EventId = $"quarantine:{envelope.SourceNamespace}:{envelope.SourceEventId}",
                    SchemaVersion = DeliveryEventSchemaVersion.Value,
                    TenantId = envelope.TenantId,
                    MessageId = envelope.MessageId,
                    RecipientId = envelope.RecipientId,
                    AttemptId = null,
                    RouteVersionId = envelope.RouteVersionId,
                    Type = MapQuarantineEventType(envelope.Kind),
                    OccurredAt = envelope.OccurredAt,
                    ObservedAt = _observedAt,
                    ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
                    SourceNamespace = envelope.SourceNamespace,
                    SourceEventId = envelope.SourceEventId,
                    Quarantined = true,
                    QuarantineReason = quarantineReason,
                    RawEventRef = envelope.RawEventRef
                }
            };
        }

        private static DeliveryEventType MapQuarantineEventType(string kind) =>
            kind.Trim().ToLowerInvariant() switch
            {
                "accepted" => DeliveryEventType.RemoteAccepted,
                "delay" => DeliveryEventType.Delay,
                "bounce" => DeliveryEventType.Bounce,
                "complaint" => DeliveryEventType.Complaint,
                _ => DeliveryEventType.RemoteAccepted
            };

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
    }
}
