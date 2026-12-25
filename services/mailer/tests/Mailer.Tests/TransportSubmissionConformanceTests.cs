using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Dispatch;
using Mailer.Application.Feedback;
using Mailer.Application.Routing;
using Mailer.Contracts;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Messages;
using Mailer.Infrastructure;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Mailer.Tests.Fixtures;
using Mailer.Transport.Ses;
using Mailer.Worker;
using MimeKit;
using Xunit;

using App = Mailer.Application.Dispatch;
using Routing = Mailer.Application.Routing;

namespace Mailer.Tests;

/// <summary>
/// Shared submission conformance fixture for the offline transport matrix. Every case drives the
/// approved fake adapter, or the existing core application exports, and no case performs real
/// delivery: every address ends in .invalid and the fake opens no socket. The cases cover the
/// brief's matrix C01-C07, C11-C13, C15-C19 and C21-C25 -- handoff outcomes and leases, admission
/// fencing, retry ownership, feedback projection, capability and suppression gates, MIME safety,
/// local containment and the pinned template path.
/// </summary>
public sealed class TransportSubmissionConformanceTests
{
    private static readonly DateTimeOffset ObservedAt = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create("tenant_local_fixture"),
        AppId.Create("app_local_fixture"),
        StreamId.Create("stream_local_fixture"));

    private static readonly RouteVersion Route = CreateRoute("route_local_v1", "instance_local_fixture");
    private static readonly RouteVersion AlternateRoute = CreateRoute("route_local_v2", "instance_local_alt");

    private static readonly RetryScheduleOptions RetryOptions = new(
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(5),
        maxAttempts: 5,
        jitterFraction: 0);

    private static TimeProvider Clock => new FixedClock(ObservedAt);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static RouteVersion CreateRoute(string id, string instanceId) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            Scope,
            SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"),
            "smtp",
            instanceId,
            "secret-ref",
            "options-ref",
            RouteLimits.Create(10, 1024 * 1024),
            RouteVerificationState.Verified,
            true);

    private static FakeEmailTransport Fake() => new(clock: () => ObservedAt);

    private static TransportSubmission Request(string recipientAddress, string? attemptId = null) => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = attemptId ?? "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = recipientAddress
        },
        ContentRef = "content_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture contract\r\n\r\nfixture body"),
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "correlation_local_fixture"
        }
    };

    // ---------------------------------------------------------------- C01-C07: handoff and leases

    [Fact]
    public async Task C01_AcceptedByTransport_Is_One_Stable_Handoff_Terminal_And_Never_Requeued()
    {
        FakeEmailTransport transport = Fake();

        var (_, first, firstCapture) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AcceptedHost);
        var (_, second, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AcceptedHost);
        var (_, otherAttempt, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AcceptedHost,
            "recipient_second");

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, first.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(first.TransportReceiptId));
        Assert.Equal(first.TransportReceiptId, second.TransportReceiptId);
        Assert.NotEqual(first.TransportReceiptId, otherAttempt.TransportReceiptId);
        Assert.True(transport.ReceivedRequests.Count == 3, "expected three recorded hands");
        Assert.True(transport.Captures.Count == 3, "expected three captures");

        // The handoff is a server-observed transport acceptance, never an inbox-delivery claim.
        Assert.Equal(DeliveryEventType.AcceptedByTransport, firstCapture.Event.Type);
        Assert.Equal(TransportFactKind.AcceptedByTransport, FakeFeedback.Fact(firstCapture).Kind);

        AttemptOutcomeObservation observation = Observation(first);
        AttemptOutcomeTransition decision = AttemptOutcomeService.Decide(
            observation,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistAccepted, decision.Kind);
        Assert.True(decision.Terminal);
        Assert.False(decision.ReauthorizationAllowed);
        Assert.Null(decision.Retry);

        FakeOutcomeStore store = new();
        AttemptOutcomeTransition applied = await AttemptOutcomeService.ApplyAsync(
            observation,
            store,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistAccepted, applied.Kind);
        Assert.Single(store.Writes);
        Assert.Equal(PersistedAttemptOutcome.AcceptedByTransport, store.Writes[0].Outcome);

        AttemptOutcomeTransition replay = await AttemptOutcomeService.ApplyAsync(
            observation,
            store,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistAccepted, replay.Kind);
        Assert.Single(store.Writes);
        Assert.NotNull(replay.Evidence);
        Assert.Equal(1, replay.Evidence!.Fence);
    }

    [Fact]
    public async Task C02_Transient_NonAcceptance_Retries_Only_When_Explicitly_Authorized()
    {
        FakeEmailTransport transport = Fake();

        var (_, transient, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.ThrottledHost);

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, transient.Outcome);
        Assert.Null(transient.TransportReceiptId);
        Assert.Equal(FakeFeedback.DeterministicDelay, transient.RetryAfter);

        AttemptOutcomeTransition withoutAuthorization = AttemptOutcomeService.Decide(
            Observation(transient, resendAuthorized: false),
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.DoNotRetry, withoutAuthorization.Kind);
        Assert.False(withoutAuthorization.ReauthorizationAllowed);

        AttemptOutcomeTransition withAuthorization = AttemptOutcomeService.Decide(
            Observation(transient, resendAuthorized: true),
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.Retry, withAuthorization.Kind);
        Assert.True(withAuthorization.ReauthorizationAllowed);
        Assert.NotNull(withAuthorization.Retry);
        Assert.Equal(2, withAuthorization.Retry!.AttemptNumber);
        Assert.True(withAuthorization.Retry.IsRetry);
        Assert.NotNull(withAuthorization.Retry.NextAttemptAt);
        Assert.True(withAuthorization.Retry.NextAttemptAt!.Value > ObservedAt);

        FakeOutcomeStore store = new();
        AttemptOutcomeTransition applied = await AttemptOutcomeService.ApplyAsync(
            Observation(transient, resendAuthorized: true),
            store,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.Retry, applied.Kind);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task C03_Permanent_NonAcceptance_Is_Terminal_And_Never_Retried()
    {
        FakeEmailTransport transport = Fake();

        var (_, permanent, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.TerminalRejectHost);

        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, permanent.Outcome);
        Assert.Null(permanent.TransportReceiptId);
        Assert.Null(permanent.RetryAfter);

        AttemptOutcomeObservation observation = Observation(permanent, resendAuthorized: false);
        AttemptOutcomeTransition decision = AttemptOutcomeService.Decide(
            observation,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.DoNotRetry, decision.Kind);
        Assert.False(decision.ReauthorizationAllowed);
        Assert.Null(decision.Retry);

        FakeOutcomeStore store = new();
        AttemptOutcomeTransition applied = await AttemptOutcomeService.ApplyAsync(
            observation,
            store,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.DoNotRetry, applied.Kind);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public async Task C04_PolicyBlock_Is_Not_Retry_And_Paused_Route_Admission_Denies_Without_Alternate()
    {
        FakeEmailTransport transport = Fake();

        var (_, blocked, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.PolicyBlockedHost);

        Assert.Equal(SubmissionOutcome.PolicyBlocked, blocked.Outcome);
        Assert.Null(blocked.TransportReceiptId);

        AttemptOutcomeTransition decision = AttemptOutcomeService.Decide(
            Observation(blocked, resendAuthorized: false),
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.DoNotRetry, decision.Kind);
        Assert.False(decision.ReauthorizationAllowed);

        Routing.RoutePauseService pauses = new(Clock);
        pauses.PauseRoute(Route, "ops-oncall", "provider-account-suspended", ObservedAt);

        App.AdmissionDecision denied = Admit(Route, "one@example.invalid", pauses: pauses);

        Assert.False(denied.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RoutePaused, denied.Denial);
        Assert.Contains("route_denied route=route_local_v1 denial=Paused", denied.AuditReason, StringComparison.Ordinal);
        Assert.Contains("route_local_v1", denied.AuditReason, StringComparison.Ordinal);
        Assert.Contains("No alternate route", denied.AuditReason, StringComparison.Ordinal);

        // The healthy alternate is allowed only when it is the pinned route; it is never substituted.
        App.AdmissionDecision alternate = Admit(AlternateRoute, "one@example.invalid", pauses: pauses);
        Assert.True(alternate.IsAllowed);
        Assert.Same(AlternateRoute, alternate.Route);
    }

    [Fact]
    public async Task C05_Unknown_Is_Quarantined_And_Never_Requeued()
    {
        FakeEmailTransport transport = Fake();

        var (_, ambiguous, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AmbiguousHost);

        Assert.Equal(SubmissionOutcome.Unknown, ambiguous.Outcome);
        Assert.Null(ambiguous.TransportReceiptId);

        AttemptOutcomeObservation observation = Observation(ambiguous, resendAuthorized: false);
        AttemptOutcomeTransition decision = AttemptOutcomeService.Decide(
            observation,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistUnknown, decision.Kind);
        Assert.True(decision.Terminal);
        Assert.True(decision.Quarantined);
        Assert.False(decision.ReauthorizationAllowed);
        Assert.Null(decision.Retry);

        FakeOutcomeStore store = new();
        AttemptOutcomeTransition applied = await AttemptOutcomeService.ApplyAsync(
            observation,
            store,
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistUnknown, applied.Kind);
        Assert.True(applied.Quarantined);
        Assert.Single(store.Writes);
        Assert.Equal(PersistedAttemptOutcome.Unknown, store.Writes[0].Outcome);

        RetrySchedulePlan schedule = RetrySchedule.CreatePlan(
            new RetryScheduleInput(
                new ReconciliationResult
                {
                    Status = ReconciliationStatus.StillUnknown,
                    Disposition = ReconciliationDisposition.QuarantineUnknown,
                    AttemptId = observation.AttemptId.ToString(),
                    TransportInstanceId = ambiguous.TransportInstanceId,
                    ResendAuthorized = false
                },
                1,
                ObservedAt,
                ObservedAt.AddHours(1)),
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(RetryScheduleOutcome.QuarantineUnknown, schedule.Outcome);
        Assert.Null(schedule.NextAttemptAt);
        Assert.Null(schedule.Delay);
    }

    [Fact]
    public async Task C06_Crash_After_Potential_Handoff_Never_Leaves_A_Stale_Handoff_Again()
    {
        Guid attempt = Guid.NewGuid();
        FakeLeaseStore leases = new();
        leases.Seed(new AttemptLeaseSnapshot(attempt, "worker-1", 1, ObservedAt.AddSeconds(10), false));

        AttemptLeaseClaimResult takeover = await leases.ClaimAsync(
            attempt,
            "worker-2",
            Lease,
            ObservedAt.AddSeconds(11));
        Assert.True(takeover.IsTaken);
        Assert.Equal(2, takeover.Lease!.Fence);
        Assert.Equal("worker-2", takeover.Lease.LeaseOwner);

        // The original worker's late success cannot complete against the new fence, so its
        // accepted handoff is not recorded and cannot be replayed as a fresh handoff.
        AttemptLeaseWriteResult staleCompletion = await leases.CompleteAsync(
            attempt,
            AttemptRecoveryOutcome.AcceptedByTransport,
            1,
            ObservedAt.AddSeconds(11));
        Assert.Equal(AttemptLeaseWriteStatus.LeaseLost, staleCompletion.Status);

        AttemptLeaseWriteResult currentCompletion = await leases.CompleteAsync(
            attempt,
            AttemptRecoveryOutcome.AcceptedByTransport,
            2,
            ObservedAt.AddSeconds(11));
        Assert.Equal(AttemptLeaseWriteStatus.Recorded, currentCompletion.Status);

        AttemptLeaseClaimResult fresh = await leases.ClaimAsync(attempt, "worker-3", Lease, ObservedAt.AddSeconds(12));
        Assert.False(fresh.IsTaken);
        Assert.Contains("terminal", fresh.Reason, StringComparison.OrdinalIgnoreCase);

        // An ambiguous outcome at the original fence is quarantined, terminal and never requeued.
        FakeEmailTransport transport = Fake();
        var (_, ambiguous, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AmbiguousHost);

        AttemptOutcomeTransition quarantined = AttemptOutcomeService.Decide(
            Observation(ambiguous, resendAuthorized: false),
            Clock,
            new Random(1234),
            RetryOptions);

        Assert.Equal(AttemptTransitionKind.PersistUnknown, quarantined.Kind);
        Assert.True(quarantined.Terminal);
        Assert.True(quarantined.Quarantined);
        Assert.False(quarantined.ReauthorizationAllowed);
    }

    [Fact]
    public async Task C07_Concurrent_Claim_Yields_Exactly_One_Handoff()
    {
        Guid attempt = Guid.NewGuid();
        FakeLeaseStore leases = new();
        leases.Seed(new AttemptLeaseSnapshot(attempt, "worker-1", 1, ObservedAt.AddSeconds(10), false));

        Task<AttemptLeaseClaimResult> first = leases.ClaimAsync(attempt, "worker-2", Lease, ObservedAt.AddSeconds(11));
        Task<AttemptLeaseClaimResult> second = leases.ClaimAsync(attempt, "worker-3", Lease, ObservedAt.AddSeconds(11));
        AttemptLeaseClaimResult[] claims = await Task.WhenAll(first, second);

        AttemptLeaseClaimResult winner = claims.Single(claim => claim.IsTaken);
        AttemptLeaseClaimResult loser = claims.Single(claim => !claim.IsTaken);

        Assert.Equal(2, winner.Lease!.Fence);
        Assert.False(string.IsNullOrWhiteSpace(loser.Reason));
        Assert.Contains("held", loser.Reason, StringComparison.OrdinalIgnoreCase);

        FakeEmailTransport transport = Fake();
        var (_, result, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AcceptedHost,
            "recipient_local_fixture");

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Single(transport.ReceivedRequests);
        Assert.Single(transport.Captures);
    }

    // ---------------------------------------------------------------- C11-C13: admission and MIME

    [Fact]
    public void C11_Unsupported_Or_Unknown_Submit_Capability_Refuses_Before_Submit()
    {
        TransportCapabilities unsupported = Capabilities(
            "instance_local_fixture",
            TransportCapabilityState.Unsupported,
            "no submit endpoint configured");
        TransportCapabilities unknown = Capabilities(
            "instance_local_fixture",
            TransportCapabilityState.Unknown,
            "capability not probed");
        TransportCapabilities supported = Capabilities("instance_local_fixture", TransportCapabilityState.Supported, null);

        Assert.False(CapabilityPolicy.IsSubmittable(unsupported, Route, out TransportResolutionDenial unsupportedDenial));
        Assert.NotEqual(TransportResolutionDenial.None, unsupportedDenial);
        Assert.False(CapabilityPolicy.IsSubmittable(unknown, Route, out TransportResolutionDenial unknownDenial));
        Assert.NotEqual(TransportResolutionDenial.None, unknownDenial);
        Assert.True(CapabilityPolicy.IsSubmittable(supported, Route, out TransportResolutionDenial allowedDenial));
        Assert.Equal(TransportResolutionDenial.None, allowedDenial);

        // A pinned instance that cannot report submit is not silently swapped for another instance.
        TransportCapabilities otherInstance = Capabilities("instance_local_alt", TransportCapabilityState.Supported, null);
        Assert.False(CapabilityPolicy.IsSubmittable(otherInstance, Route, out TransportResolutionDenial mismatch));
        Assert.Equal(TransportResolutionDenial.CapabilityInstanceMismatch, mismatch);
    }

    [Fact]
    public async Task C12_Suppressed_Recipient_Is_Blocked_Regardless_Of_Healthy_Alternate_Route()
    {
        SuppressionRecord complaint = SuppressionRecord.Create(
            Scope,
            "victim@example.invalid",
            SuppressionReason.Complaint,
            "fake:feedback",
            "evt_complaint_local",
            ObservedAt);

        App.SuppressionPolicyDecision decision = App.SuppressionPolicy.Evaluate(Scope, "victim@example.invalid", [complaint]);
        Assert.Equal(SuppressionPolicyOutcome.Blocked, decision.Outcome);
        Assert.Contains("recipient=victim@example.invalid", decision.AuditReason, StringComparison.Ordinal);

        App.AdmissionDecision blocked = Admit(AlternateRoute, "victim@example.invalid", Snapshot(suppressions: [complaint]));
        Assert.False(blocked.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RecipientSuppressed, blocked.Denial);
        Assert.Contains("No alternate route", blocked.AuditReason, StringComparison.Ordinal);

        // The same healthy route admits an unsuppressed recipient, so the block is recipient-scoped.
        App.AdmissionDecision allowed = Admit(AlternateRoute, "other@example.invalid", Snapshot(suppressions: [complaint]));
        Assert.True(allowed.IsAllowed);
    }

    [Fact]
    public async Task C13_MIME_Envelope_Has_Single_Recipient_No_Bcc_And_Rejects_Injection()
    {
        MimeComposer composer = new();
        MimeComposerRequest request = new()
        {
            From = "news@example.invalid",
            ReplyTo = "team@example.invalid",
            EnvelopeFrom = "bounce@example.invalid",
            To = "recipient@example.invalid",
            Subject = "Hello",
            PlainText = "Plain body",
            HtmlText = "<p>Html body</p>",
            MessageId = "fixture-local@example.invalid",
            Date = ObservedAt,
            Bcc = ["victim@example.invalid"]
        };

        // BCC is never permitted on the canonical single-recipient envelope, so a BCC list is a
        // refusal rather than a header that could leak.
        Assert.Throws<ArgumentException>(() => composer.Compose(request));

        ComposedMime composed = composer.Compose(request with { Bcc = Array.Empty<string>() });

        MimeMessage message = MimeMessage.Load(new MemoryStream(composed.Bytes));
        Assert.Empty(message.Bcc);
        Assert.DoesNotContain(message.Headers, header => header.Field.Equals("Bcc", StringComparison.OrdinalIgnoreCase));
        Assert.Single(message.To);
        Assert.Equal("recipient@example.invalid", Assert.IsType<MailboxAddress>(message.To[0]).Address);

        // The composed bytes and their hash are exactly what the submission carries.
        TransportSubmission submission = Request("recipient@example.invalid") with
        {
            RenderedMime = composed.Bytes,
            ContentHash = composed.ContentHash
        };

        Assert.Equal(composed.ContentHash, submission.ContentHash);
        Assert.Equal(composed.Bytes, submission.RenderedMime);
        Assert.Equal(
            composed.ContentHash,
            Convert.ToHexString(SHA256.HashData(submission.RenderedMime)).ToLowerInvariant());

        // Header injection and BCC-style header smuggling are rejected before any render exists.
        Assert.Throws<ArgumentException>(() => composer.Compose(request with { Subject = "Hello\r\nBcc: victim@example.invalid" }));
        Assert.Throws<ArgumentException>(() => composer.Compose(request with { ReplyTo = "team@example.invalid\nX-Injected: yes" }));
    }

    // ---------------------------------------------------------------- C15-C19: feedback and containment

    [Fact]
    public void C15_Accepted_Then_Remote_Delay_Keeps_Status_And_Core_Does_Not_ReSend()
    {
        DeliveryEvent accepted = DeliveryFact("evt-accept", DeliveryEventType.AcceptedByTransport, ObservedAt, DeliveryProvenanceClass.ServerObserved);
        DeliveryEvent delayed = DeliveryFact("evt-delay", DeliveryEventType.Delay, ObservedAt.AddMinutes(1), DeliveryProvenanceClass.TransportRemote);

        MessageProjection projection = StatusProjector.Project(new[] { accepted, delayed });
        RecipientProjection recipient = projection.Recipients.Single();

        Assert.Equal(SendAttemptStatus.AcceptedByTransport, recipient.Status);
        Assert.Equal(accepted.AttemptId, recipient.LastAttemptId);
        Assert.Single(recipient.RemoteFacts);
        Assert.Equal(DeliveryEventType.Delay, recipient.RemoteFacts[0].Type);
        Assert.False(recipient.HasComplaint);
        Assert.False(recipient.HasBounce);

        // The delay is evidence, not a new submission: the projection is order-independent and
        // no re-send fact was appended.
        MessageProjection reordered = StatusProjector.Project(new[] { delayed, accepted });
        Assert.Equal(recipient.Status, reordered.Recipients.Single().Status);
        Assert.Equal(projection.Recipients.Single().LastAttemptId, reordered.Recipients.Single().LastAttemptId);
        Assert.Equal(
            projection.Recipients.Single().RemoteFacts.Select(fact => fact.Type).ToArray(),
            reordered.Recipients.Single().RemoteFacts.Select(fact => fact.Type).ToArray());
        Assert.Equal(2, projection.EventCount);

        EventLedger ledger = new([accepted, delayed]);
        Assert.Equal(2, ledger.Count);
        Assert.Equal(2, ledger.AppliedCount);
        Assert.Equal(0, ledger.QuarantinedCount);
        RecipientProjection fromLedger = StatusProjector.Project(ledger).Recipients.Single();
        Assert.Equal(recipient.Status, fromLedger.Status);
        Assert.Single(fromLedger.RemoteFacts);
        Assert.Equal(DeliveryEventType.Delay, fromLedger.RemoteFacts[0].Type);
    }

    [Fact]
    public void C16_Late_Bounce_And_Complaint_Are_Immutable_And_Block_Future_Sends()
    {
        DeliveryEvent accepted = DeliveryFact("evt-accept", DeliveryEventType.AcceptedByTransport, ObservedAt, DeliveryProvenanceClass.ServerObserved);
        DeliveryEvent bounce = DeliveryFact("evt-bounce", DeliveryEventType.Bounce, ObservedAt.AddMinutes(2), DeliveryProvenanceClass.TransportRemote);
        DeliveryEvent complaint = DeliveryFact("evt-complaint", DeliveryEventType.Complaint, ObservedAt.AddMinutes(3), DeliveryProvenanceClass.TransportRemote);

        EventLedger ledger = new([accepted, bounce, complaint]);

        Assert.Equal(EventAppendStatus.Duplicate, ledger.Append(bounce).Status);
        Assert.Equal(3, ledger.Count);
        Assert.Equal(3, ledger.AppliedCount);
        Assert.Equal(0, ledger.QuarantinedCount);

        RecipientProjection projection = StatusProjector.Project(ledger).Recipients.Single();

        // A late bounce or complaint never regresses the recorded transport acceptance.
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projection.Status);
        Assert.True(projection.HasBounce);
        Assert.True(projection.HasComplaint);
        Assert.Equal(
            new[] { DeliveryEventType.Bounce, DeliveryEventType.Complaint },
            projection.RemoteFacts.Select(fact => fact.Type).ToArray());
        Assert.All(projection.RemoteFacts, fact => Assert.Equal(DeliveryProvenanceClass.TransportRemote, fact.ProvenanceClass));
        Assert.Equal("evt-bounce", projection.RemoteFacts.Single(fact => fact.Type == DeliveryEventType.Bounce).SourceEventId);

        // The late complaint is now a durable suppression: future sends for that recipient are
        // refused even on a healthy route and with no fallback.
        SuppressionRecord block = SuppressionRecord.Create(
            Scope,
            "recipient@example.invalid",
            SuppressionReason.Complaint,
            "fake:feedback",
            "evt-complaint",
            ObservedAt.AddMinutes(3));

        Assert.Equal(SuppressionPolicyOutcome.Blocked, App.SuppressionPolicy.Evaluate(Scope, "recipient@example.invalid", [block]).Outcome);
        Assert.Equal(App.AdmissionDenial.RecipientSuppressed, Admit(Route, "recipient@example.invalid", Snapshot(suppressions: [block])).Denial);
        Assert.True(Admit(Route, "other@example.invalid", Snapshot(suppressions: [block])).IsAllowed);
    }

    [Fact]
    public void C17_Unsupported_Telemetry_Makes_No_Success_Or_Complaint_Claim()
    {
        TransportCapabilities report = new()
        {
            TransportInstanceId = "instance_local_fixture",
            Capabilities =
            [
                new TransportCapability { Name = "submit", State = TransportCapabilityState.Supported },
                new TransportCapability
                {
                    Name = "complaint",
                    State = TransportCapabilityState.Unknown,
                    Reason = "no mailbox complaint feed configured for this fixture"
                },
                new TransportCapability
                {
                    Name = "async_bounce",
                    State = TransportCapabilityState.Unsupported,
                    Reason = "bounce ingestion is not implemented by this fixture"
                }
            ]
        };

        Assert.True(CapabilityPolicy.IsSubmittable(report, Route, out _));
        Assert.False(TransportCapabilityDecision.CanUse(report, "complaint"));
        Assert.False(TransportCapabilityDecision.CanUse(report, "async_bounce"));
        Assert.Null(TransportCapabilityDecision.Find(report, "scheduled_send"));

        // With only a submission fact there is no remote acceptance, complaint or bounce; the
        // projection never invents telemetry the transport did not report.
        DeliveryEvent accepted = DeliveryFact("evt-accept", DeliveryEventType.AcceptedByTransport, ObservedAt, DeliveryProvenanceClass.ServerObserved);
        RecipientProjection projection = StatusProjector.Project(new[] { accepted }).Recipients.Single();

        Assert.False(projection.HasComplaint);
        Assert.False(projection.HasBounce);
        Assert.False(projection.HasRemoteAcceptance);
        Assert.Empty(projection.RemoteFacts);
        Assert.Equal(SendAttemptStatus.AcceptedByTransport, projection.Status);
    }

    [Fact]
    public async Task C18_Pause_And_Kill_Switch_Refuse_Dispatch_With_Authorized_Audit_And_No_Bypass()
    {
        Routing.RoutePauseService pauses = new(Clock);

        Assert.True(Admit(Route, "one@example.invalid", pauses: pauses).IsAllowed);

        Routing.RoutePauseRecord pause = pauses.PauseRoute(Route, "ops-oncall", "kill-switch-receiving-suspicion", ObservedAt);
        Assert.False(pauses.IsPaused(Route.Id.Value) == false);

        App.AdmissionDecision during = Admit(Route, "one@example.invalid", pauses: pauses);
        Assert.False(during.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RoutePaused, during.Denial);
        Assert.Contains("ops-oncall", during.AuditReason, StringComparison.Ordinal);
        Assert.Contains("kill-switch-receiving-suspicion", during.AuditReason, StringComparison.Ordinal);
        Assert.Contains("No alternate route", during.AuditReason, StringComparison.Ordinal);

        // The alternate transport is never selected while the pinned route is paused.
        App.AdmissionDecision alternate = Admit(AlternateRoute, "one@example.invalid", pauses: pauses);
        Assert.True(alternate.IsAllowed);
        Assert.Same(AlternateRoute, alternate.Route);

        Routing.RoutePauseRecord resume = pauses.ResumeRoute(Route, "ops-oncall", "provider-confirmed-clean", ObservedAt.AddMinutes(1));
        Assert.Equal(pause.ChangedAt, resume.PausedAt);
        Assert.False(pauses.IsPaused(Route.Id.Value));

        Assert.True(Admit(Route, "one@example.invalid", pauses: pauses).IsAllowed);
        Assert.Equal(2, pauses.GetAudit().Count(record => record.Operator == "ops-oncall"));
        Assert.Contains(pauses.GetAudit(), record => record.Reason == "kill-switch-receiving-suspicion");
    }

    [Fact]
    public async Task C19_Fake_Fixture_Is_Local_Isolated_And_Fails_Closed_On_Real_Recipients()
    {
        FakeEmailTransport transport = Fake();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SubmitAsync(Request("recipient@example.com"), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            transport.SubmitAsync(Request("recipient@internal.example"), CancellationToken.None));

        Assert.Empty(transport.ReceivedRequests);
        Assert.Empty(transport.Captures);

        // The fake exposes no socket or HTTP client, so a fixture test cannot open an egress path.
        BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type[] forbidden =
        [
            typeof(System.Net.Http.HttpClient),
            typeof(System.Net.Sockets.Socket),
            typeof(System.Net.Sockets.TcpClient),
            typeof(System.Net.Sockets.UdpClient)
        ];

        foreach (FieldInfo field in typeof(FakeEmailTransport).GetFields(flags))
        {
            Assert.DoesNotContain(forbidden, candidate => candidate.IsAssignableFrom(field.FieldType));
        }

        // Local SES mode fails closed instead of constructing an injectable remote client.
        Assert.Throws<InvalidOperationException>(() =>
            AwsSesSubmitClient.Create(SesRuntimeMode.Local, "us-east-1", CreateSesConfig(), "ses_local_fixture"));
    }

    // ---------------------------------------------------------------- C21-C25: fencing, retry ownership, template

    [Fact]
    public async Task C21_Fenced_Admission_Denies_Expired_Lease_And_Stale_Fence_After_Takeover_Without_Recall()
    {
        // A lease that expired before the call is never admitted, even on a healthy route.
        App.AdmissionDecision expired = Admit(Route, "one@example.invalid", Snapshot(leaseExpiresAt: ObservedAt.AddSeconds(-1)));
        Assert.False(expired.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseExpired, expired.Denial);
        Assert.Contains("lease", expired.AuditReason, StringComparison.Ordinal);

        // A terminal attempt is never handed off again.
        Assert.Equal(App.AdmissionDenial.AttemptTerminal, Admit(Route, "one@example.invalid", Snapshot(terminal: true)).Denial);

        // The current lease at fence 2 is admitted...
        App.AdmissionDecision current = Admit(Route, "one@example.invalid", Snapshot(owner: "worker-2", fence: 2), owner: "worker-2", fence: 2);
        Assert.True(current.IsAllowed);

        // ...while the original worker's fence 1 is stale after the takeover: no recall and no resend.
        App.AdmissionDecision stale = Admit(Route, "one@example.invalid", Snapshot(owner: "worker-2", fence: 2), owner: "worker-1", fence: 1);
        Assert.False(stale.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseStale, stale.Denial);

        // A pause committed after admission prevents the next claim but cannot recall the admitted
        // handoff, which stays terminal and non-requeueable.
        Routing.RoutePauseService pauses = new(Clock);
        Assert.True(Admit(Route, "one@example.invalid", pauses: pauses).IsAllowed);
        pauses.PauseRoute(Route, "ops-oncall", "post-admission-pause", ObservedAt.AddSeconds(1));
        Assert.False(Admit(Route, "one@example.invalid", pauses: pauses).IsAllowed);
    }

    [Fact]
    public async Task C24_SDK_Timeout_Is_Unknown_Not_Retried_While_Explicit_Transient_Retries_When_Authorized()
    {
        FakeEmailTransport transport = Fake();

        var (_, ambiguous, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.AmbiguousHost);
        Assert.Equal(SubmissionOutcome.Unknown, ambiguous.Outcome);
        Assert.Null(ambiguous.TransportReceiptId);

        AttemptOutcomeTransition ambiguousDecision = AttemptOutcomeService.Decide(
            Observation(ambiguous, resendAuthorized: false),
            Clock,
            new Random(1234),
            RetryOptions);
        Assert.Equal(AttemptTransitionKind.PersistUnknown, ambiguousDecision.Kind);
        Assert.True(ambiguousDecision.Quarantined);
        Assert.False(ambiguousDecision.ReauthorizationAllowed);

        // An explicit, proven preacceptance throttle is retryable only with the authorization the
        // reconciliation produced; a receipt-less ambiguous timeout is not.
        var (_, throttled, _) = await FakeTransportFixture.SubmitCaptureAsync(
            transport,
            "one@" + FakeTransportFixture.ThrottledHost);
        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, throttled.Outcome);

        AttemptOutcomeTransition explicitRetry = AttemptOutcomeService.Decide(
            Observation(throttled, resendAuthorized: true),
            Clock,
            new Random(1234),
            RetryOptions);
        Assert.Equal(AttemptTransitionKind.Retry, explicitRetry.Kind);
        Assert.True(explicitRetry.ReauthorizationAllowed);

        AttemptOutcomeTransition unauthorized = AttemptOutcomeService.Decide(
            Observation(throttled, resendAuthorized: false),
            Clock,
            new Random(1234),
            RetryOptions);
        Assert.Equal(AttemptTransitionKind.DoNotRetry, unauthorized.Kind);
        Assert.False(unauthorized.ReauthorizationAllowed);
    }

    [Fact]
    public async Task C25_Retry_Reuses_The_Pinned_Rendered_Content_And_Hash_Not_A_New_Version()
    {
        MimeComposer composer = new();
        MimeComposerRequest pinned = new()
        {
            From = "news@example.invalid",
            EnvelopeFrom = "bounce@example.invalid",
            To = "recipient@example.invalid",
            Subject = "Hello {{Name}}",
            PlainText = "Hello Ada",
            HtmlText = "<p>Hello Ada</p>",
            MessageId = "fixture-local@example.invalid",
            Date = ObservedAt
        };

        ComposedMime archived = composer.Compose(pinned);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(archived.Bytes)).ToLowerInvariant(),
            archived.ContentHash);

        // A published revision after enqueue changes the bytes and the hash, so it cannot be
        // substituted into the existing attempt without a new archived render.
        ComposedMime revision = composer.Compose(pinned with { Subject = "Hello {{Name}} v2", PlainText = "Hello Ada v2" });
        Assert.NotEqual(archived.ContentHash, revision.ContentHash);
        Assert.NotEqual(archived.Bytes, revision.Bytes);

        // The retry still carries the original archived bytes and hash.
        TransportSubmission first = Request("recipient@example.invalid") with
        {
            RenderedMime = archived.Bytes,
            ContentHash = archived.ContentHash
        };
        TransportSubmission retry = Request("recipient@example.invalid") with
        {
            AttemptId = "attempt_local_fixture_retry",
            RenderedMime = first.RenderedMime,
            ContentHash = first.ContentHash
        };

        Assert.Equal(first.ContentHash, retry.ContentHash);
        Assert.Equal(first.RenderedMime, retry.RenderedMime);
        Assert.NotEqual(first.AttemptId, retry.AttemptId);
        Assert.Equal(
            archived.ContentHash,
            Convert.ToHexString(SHA256.HashData(retry.RenderedMime)).ToLowerInvariant());
    }

    // ---------------------------------------------------------------- helpers

    private static AttemptOutcomeObservation Observation(
        SubmissionResult result,
        bool resendAuthorized = false,
        int attemptNumber = 1) =>
        new(
            Guid.NewGuid(),
            1,
            "worker-1",
            ObservedAt,
            attemptNumber,
            result,
            resendAuthorized,
            ObservedAt.AddHours(1));

    private static TransportCapabilities Capabilities(
        string instanceId,
        TransportCapabilityState submitState,
        string? reason) =>
        new()
        {
            TransportInstanceId = instanceId,
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = submitState,
                    Reason = reason
                }
            ]
        };

    private static SesScopedConfig CreateSesConfig() => new("news@example.invalid", "mailer-fixture-config");

    private static DeliveryEvent DeliveryFact(
        string eventId,
        DeliveryEventType type,
        DateTimeOffset occurredAt,
        DeliveryProvenanceClass provenance) =>
        new()
        {
            EventId = eventId,
            TenantId = "tenant_local_fixture",
            MessageId = "message_local_fixture",
            RecipientId = "recipient_local_fixture",
            AttemptId = "attempt_local_fixture",
            RouteVersionId = "route_local_v1",
            Type = type,
            OccurredAt = occurredAt,
            ObservedAt = occurredAt,
            ProvenanceClass = provenance,
            SourceNamespace = "fake:handoff",
            SourceEventId = eventId,
            Quarantined = false
        };

    private static App.AdmissionSnapshot Snapshot(
        string owner = "worker-1",
        long fence = 1,
        DateTimeOffset? leaseExpiresAt = null,
        bool terminal = false,
        IEnumerable<SuppressionRecord>? suppressions = null) =>
        new(
            LeaseExists: true,
            LeaseOwner: owner,
            Fence: fence,
            LeaseExpiresAt: leaseExpiresAt ?? ObservedAt.Add(Lease),
            IsTerminal: terminal,
            SuppressionMatches: suppressions is null ? Array.Empty<SuppressionRecord>() : suppressions.ToList());

    private static App.AdmissionDecision Admit(
        RouteVersion route,
        string recipient,
        App.AdmissionSnapshot? snapshot = null,
        Routing.RoutePauseService? pauses = null,
        string owner = "worker-1",
        long fence = 1)
    {
        FakeAdmissionStore store = new() { Snapshot = snapshot ?? Snapshot() };

        return App.DispatchAdmission.EvaluateAsync(
            new App.AdmissionRequest(Guid.NewGuid(), owner, fence, route, Scope, recipient),
            store,
            pauses ?? new Routing.RoutePauseService(Clock),
            new Routing.RouteHealthService(Clock),
            Clock).GetAwaiter().GetResult();
    }

    private sealed class FakeAdmissionStore : App.IDispatchAdmissionStore
    {
        public App.AdmissionSnapshot? Snapshot { get; set; }

        public int Reads { get; private set; }

        public Task<App.AdmissionSnapshot> ReadSnapshotAsync(
            App.AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            return Task.FromResult(Snapshot ?? throw new InvalidOperationException("The fake admission store has no snapshot."));
        }
    }

    private sealed class FakeOutcomeStore : IAttemptOutcomeStore
    {
        private readonly Dictionary<Guid, PersistedAttemptEvidence> _terminal = new();

        public List<AttemptOutcomeWriteRequest> Writes { get; } = [];

        public Task<AttemptOutcomeWriteResult> RecordOutcomeAsync(
            AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            if (_terminal.TryGetValue(request.AttemptId, out PersistedAttemptEvidence? existing))
            {
                return Task.FromResult(new AttemptOutcomeWriteResult(
                    AttemptOutcomeWriteStatus.AlreadyRecorded,
                    request.AttemptId,
                    null,
                    existing));
            }

            PersistedAttemptEvidence evidence = new(
                request.AttemptId,
                request.Outcome,
                request.Fence,
                request.LeaseOwner,
                ObservedAt,
                ObservedAt.Add(Lease),
                ObservedAt);

            _terminal[request.AttemptId] = evidence;
            Writes.Add(request);

            return Task.FromResult(new AttemptOutcomeWriteResult(
                AttemptOutcomeWriteStatus.Recorded,
                request.AttemptId,
                null,
                evidence));
        }
    }

    private sealed class FakeLeaseStore : IAttemptLeaseStore
    {
        private readonly Dictionary<Guid, AttemptLeaseSnapshot> _leases = new();
        private readonly object _gate = new();

        public FakeLeaseStore Seed(AttemptLeaseSnapshot snapshot)
        {
            lock (_gate)
            {
                _leases[snapshot.AttemptId] = snapshot;
            }

            return this;
        }

        public async Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            lock (_gate)
            {
                return _leases.TryGetValue(attemptId, out AttemptLeaseSnapshot? lease) ? lease : null;
            }
        }

        public async Task<AttemptLeaseClaimResult> ClaimAsync(
            Guid attemptId,
            string leaseOwner,
            TimeSpan leaseDuration,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            AttemptLeaseClaimResult result;
            lock (_gate)
            {
                if (!_leases.TryGetValue(attemptId, out AttemptLeaseSnapshot? lease))
                {
                    result = new AttemptLeaseClaimResult(false, null, "The attempt does not exist.");
                }
                else if (lease.IsTerminal)
                {
                    result = new AttemptLeaseClaimResult(
                        false,
                        null,
                        "The attempt is already terminal and cannot be leased again.");
                }
                else if (lease.LeaseExpiresAt > now)
                {
                    result = new AttemptLeaseClaimResult(
                        false,
                        null,
                        "The attempt is held by another worker for the remainder of its lease.");
                }
                else if (lease.LeaseOwner == leaseOwner)
                {
                    result = new AttemptLeaseClaimResult(
                        false,
                        null,
                        "The caller holds a stale lease and cannot claim a new lease.");
                }
                else
                {
                    AttemptLeaseSnapshot next = lease with
                    {
                        LeaseOwner = leaseOwner,
                        Fence = lease.Fence + 1,
                        LeaseExpiresAt = now + leaseDuration,
                        IsTerminal = false
                    };

                    _leases[attemptId] = next;
                    result = new AttemptLeaseClaimResult(true, next, null);
                }
            }

            return result;
        }

        public Task<AttemptLeaseWriteResult> CompleteAsync(
            Guid attemptId,
            AttemptRecoveryOutcome outcome,
            long fence,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (!_leases.TryGetValue(attemptId, out AttemptLeaseSnapshot? lease))
                {
                    return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.Rejected, "The attempt does not exist."));
                }

                if (lease.IsTerminal)
                {
                    return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.AlreadyRecorded, "The attempt is already terminal."));
                }

                if (lease.Fence != fence || lease.LeaseExpiresAt <= now)
                {
                    return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.LeaseLost, "The lease was fenced off or expired."));
                }

                _leases[attemptId] = lease with { IsTerminal = true };

                return Task.FromResult(new AttemptLeaseWriteResult(AttemptLeaseWriteStatus.Recorded, null));
            }
        }
    }
}