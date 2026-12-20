using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Contracts;
using Mailer.Ports;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused contract tests for the feedback, reconciliation and queue ports. Local fixture
/// only: no live provider, SES, SMTP server, database or real recipient is used. The doubles
/// below implement the documented port semantics so the contracts can be exercised without
/// an adapter that does not exist yet.
/// </summary>
public sealed class PortContractTests
{
    private static readonly string[] KnownNamespaces = ["source_local_fixture"];

    private static TransportFeedbackEnvelope CreateEnvelope(string kind) => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        RecipientId = "recipient_local_fixture",
        SourceNamespace = "source_local_fixture",
        SourceEventId = "event_local_1",
        Kind = kind,
        OccurredAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        Fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportFeedbackEnvelope.FeedbackKeys.BounceType] = "permanent"
        }
    };

    private static DispatchEnqueueRequest CreateDispatchRequest(string key) => new()
    {
        DispatchKey = key,
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        RecipientId = "recipient_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        NotBefore = DateTimeOffset.UtcNow.AddSeconds(-5)
    };

    private static ReconciliationQuery CreateQuery(SubmissionOutcome outcome, string attemptId = "attempt_local_fixture") => new()
    {
        TenantId = "tenant_local_fixture",
        MessageId = "message_local_fixture",
        AttemptId = attemptId,
        RouteVersionId = "route_local_v1",
        TransportInstanceId = "transport_local_fixture",
        ObservedOutcome = outcome,
        ObservedAt = DateTimeOffset.UtcNow,
        TransportReceiptId = outcome == SubmissionOutcome.AcceptedByTransport ? "receipt_local_fixture" : null
    };

    [Fact]
    public void Capability_report_declares_explicit_unsupported_and_unknown_states()
    {
        var report = new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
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
                    Reason = "no webhook endpoint configured"
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.ScheduledSend,
                    State = TransportCapabilityState.Unknown,
                    Reason = "vendor capability not introspected"
                }
            ]
        };

        TransportCapabilities.Invariants.Validate(report);

        Assert.Equal(TransportCapabilityState.Supported, report.Find("submit")!.State);
        Assert.Equal(TransportCapabilityState.Unsupported, report.Find("feedback_webhook")!.State);
        Assert.Equal(TransportCapabilityState.Unknown, report.Find("scheduled_send")!.State);

        // An undeclared name is not support: callers must deny by default.
        Assert.Null(report.Find("not_declared"));
        Assert.Null(report.Find(" "));
    }

    [Fact]
    public void Capability_report_validation_rejects_invalid_entries()
    {
        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
            Capabilities = []
        }));

        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "   ",
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                }
            ]
        }));

        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
            Capabilities =
            [
                new TransportCapability
                {
                    Name = " ",
                    State = TransportCapabilityState.Supported
                }
            ]
        }));

        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported
                },
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Unsupported,
                    Reason = "duplicate"
                }
            ]
        }));

        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.AsyncBounce,
                    State = TransportCapabilityState.Unsupported
                }
            ]
        }));

        Assert.Throws<ArgumentException>(() => TransportCapabilities.Invariants.Validate(new TransportCapabilities
        {
            TransportInstanceId = "transport_local_fixture",
            Capabilities =
            [
                new TransportCapability
                {
                    Name = TransportCapabilities.KnownCapabilityNames.Submit,
                    State = TransportCapabilityState.Supported,
                    Reason = "should be forbidden"
                }
            ]
        }));
    }

    [Fact]
    public void Ports_assembly_exposes_no_bool_success_flag_and_no_vendor_sdk()
    {
        string[] forbiddenAssemblies = ["AWSSDK", "Amazon.", "Postal", "Mailgun", "SendGrid", "SesClient"];
        string[] referenced = typeof(IEmailTransport).Assembly
            .GetReferencedAssemblies()
            .Select(assembly => assembly.Name)
            .ToArray()!;

        foreach (string fragment in forbiddenAssemblies)
        {
            Assert.DoesNotContain(referenced, name => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }

        var booleanMembers = typeof(IEmailTransport).Assembly
            .GetExportedTypes()
            .SelectMany(type => type.GetMembers(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(member => member switch
            {
                PropertyInfo property => property.PropertyType == typeof(bool),
                MethodInfo method => method.ReturnType == typeof(bool),
                _ => false
            })
            .ToArray();

        Assert.DoesNotContain(booleanMembers, member =>
            member.Name is "Success" or "IsSuccess" or "Succeeded"
            || member.Name.Contains("success", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Dispatch_enqueue_is_idempotent_per_dispatch_key()
    {
        var queue = new InMemoryDispatchQueue();
        var request = CreateDispatchRequest("dispatch_key_local_1");

        DispatchEnqueueResult first = await queue.EnqueueAsync(request, CancellationToken.None);
        DispatchEnqueueResult repeat = await queue.EnqueueAsync(request, CancellationToken.None);

        Assert.Equal(DispatchEnqueueStatus.Enqueued, first.Status);
        Assert.Equal(DispatchEnqueueStatus.AlreadyEnqueued, repeat.Status);
        Assert.Equal(first.DispatchId, repeat.DispatchId);
        Assert.Equal(1, queue.PendingCount);
    }

    [Fact]
    public async Task Dispatch_claim_is_fenced_and_stale_completion_is_rejected()
    {
        var queue = new InMemoryDispatchQueue();
        DispatchEnqueueResult enqueued = await queue.EnqueueAsync(CreateDispatchRequest("dispatch_key_local_2"), CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, enqueued.Status);

        DispatchClaimResult claimed = await queue.ClaimAsync(
            "tenant_local_fixture",
            "worker_local",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.Claimed, claimed.Status);
        Assert.NotNull(claimed.Lease);
        Assert.True(claimed.Lease!.FencingToken > 0);
        Assert.True(claimed.Lease.ExpiresAt > DateTimeOffset.UtcNow);
        Assert.Equal(enqueued.DispatchId, claimed.Lease.DispatchId);
        Assert.Equal("attempt_local_fixture", claimed.Lease.AttemptId);
        Assert.Equal("route_local_v1", claimed.Lease.RouteVersionId);

        DispatchCompletionResult stale = await queue.CompleteAsync(new DispatchCompletionRequest
        {
            DispatchId = claimed.Lease.DispatchId,
            LeaseId = claimed.Lease.LeaseId,
            FencingToken = claimed.Lease.FencingToken - 1,
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportReceiptId = "receipt_local_fixture"
        }, CancellationToken.None);

        Assert.Equal(DispatchCompletionStatus.LeaseFenced, stale.Status);

        DispatchCompletionResult recorded = await queue.CompleteAsync(new DispatchCompletionRequest
        {
            DispatchId = claimed.Lease.DispatchId,
            LeaseId = claimed.Lease.LeaseId,
            FencingToken = claimed.Lease.FencingToken,
            Outcome = SubmissionOutcome.AcceptedByTransport,
            TransportReceiptId = "receipt_local_fixture"
        }, CancellationToken.None);

        Assert.Equal(DispatchCompletionStatus.Recorded, recorded.Status);
        Assert.Equal(1, queue.CompletedCount);
    }

    [Fact]
    public async Task Dispatch_completing_unknown_is_terminal_and_never_requeues()
    {
        var queue = new InMemoryDispatchQueue();
        DispatchEnqueueResult enqueued = await queue.EnqueueAsync(CreateDispatchRequest("dispatch_key_local_3"), CancellationToken.None);

        DispatchClaimResult claimed = await queue.ClaimAsync(
            "tenant_local_fixture",
            "worker_local",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        DispatchCompletionResult unknown = await queue.CompleteAsync(new DispatchCompletionRequest
        {
            DispatchId = claimed.Lease!.DispatchId,
            LeaseId = claimed.Lease.LeaseId,
            FencingToken = claimed.Lease.FencingToken,
            Outcome = SubmissionOutcome.Unknown
        }, CancellationToken.None);

        Assert.Equal(DispatchCompletionStatus.Recorded, unknown.Status);
        Assert.Equal(1, queue.CompletedCount);

        // The ambiguous dispatch must not reappear for another worker.
        DispatchClaimResult next = await queue.ClaimAsync(
            "tenant_local_fixture",
            "worker_other",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, next.Status);
        Assert.Null(next.Lease);
    }

    [Fact]
    public async Task Dispatch_claim_respects_not_before()
    {
        var queue = new InMemoryDispatchQueue();
        await queue.EnqueueAsync(CreateDispatchRequest("dispatch_key_local_4") with
        {
            NotBefore = DateTimeOffset.UtcNow.AddHours(1)
        }, CancellationToken.None);

        DispatchClaimResult claimed = await queue.ClaimAsync(
            "tenant_local_fixture",
            "worker_local",
            TimeSpan.FromMinutes(1),
            CancellationToken.None);

        Assert.Equal(DispatchClaimStatus.LeaseUnavailable, claimed.Status);
        Assert.Null(claimed.Lease);
    }

    [Theory]
    [InlineData("accepted", DeliveryEventType.RemoteAccepted)]
    [InlineData("delay", DeliveryEventType.Delay)]
    [InlineData("bounce", DeliveryEventType.Bounce)]
    [InlineData("complaint", DeliveryEventType.Complaint)]
    public void Event_normalizer_maps_remote_kinds_to_typed_transport_remote_facts(
        string kind,
        DeliveryEventType expected)
    {
        var normalizer = new DocumentedEventNormalizer(KnownNamespaces);

        TransportNormalizationResult result = normalizer.Normalize(CreateEnvelope(kind));

        Assert.Equal(TransportNormalizationStatus.Normalized, result.Status);
        Assert.NotNull(result.Event);
        Assert.Equal(expected, result.Event!.Type);
        Assert.Equal(DeliveryProvenanceClass.TransportRemote, result.Event.ProvenanceClass);
        Assert.False(result.Event.Quarantined);
        Assert.Null(result.Event.QuarantineReason);
        Assert.Equal("source_local_fixture", result.Event.SourceNamespace);
        Assert.Equal("event_local_1", result.Event.SourceEventId);
        Assert.Equal("attempt_local_fixture", result.Event.AttemptId);

        DeliveryEventInvariants.Validate(result.Event);
    }

    [Fact]
    public void Event_normalizer_quarantines_unknown_namespace_unknown_kind_and_malformed_envelopes()
    {
        var normalizer = new DocumentedEventNormalizer(KnownNamespaces);

        TransportNormalizationResult unknownNamespace = normalizer.Normalize(CreateEnvelope("bounce") with
        {
            SourceNamespace = "source_unregistered_fixture"
        });
        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownNamespace.Status);
        Assert.Equal("unknown_source_namespace", unknownNamespace.Reason);
        Assert.NotNull(unknownNamespace.Event);
        Assert.True(unknownNamespace.Event!.Quarantined);
        Assert.Equal("unknown_source_namespace", unknownNamespace.Event.QuarantineReason);

        TransportNormalizationResult unknownKind = normalizer.Normalize(CreateEnvelope("ping"));
        Assert.Equal(TransportNormalizationStatus.Quarantined, unknownKind.Status);
        Assert.Equal("malformed_event", unknownKind.Reason);

        TransportNormalizationResult malformed = normalizer.Normalize(CreateEnvelope("bounce") with
        {
            MessageId = "   "
        });
        Assert.Equal(TransportNormalizationStatus.Rejected, malformed.Status);
        Assert.Equal("malformed_event", malformed.Reason);
        Assert.Null(malformed.Event);
    }

    [Fact]
    public void Event_normalizer_deduplicates_by_source_namespace_and_event_id()
    {
        var deduplicator = new DeliveryEventDeduplicator();
        var normalizer = new DocumentedEventNormalizer(
            KnownNamespaces.Concat(["source_other_fixture"]));

        TransportNormalizationResult first = normalizer.Normalize(CreateEnvelope("bounce"), deduplicator);
        TransportNormalizationResult repeat = normalizer.Normalize(CreateEnvelope("bounce"), deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, first.Status);
        Assert.NotNull(first.Event);
        Assert.Equal(TransportNormalizationStatus.Duplicate, repeat.Status);
        Assert.Null(repeat.Event);
        Assert.Equal(1, deduplicator.Count);

        // Same source event id under a different namespace is a distinct fact.
        TransportNormalizationResult otherNamespace = normalizer.Normalize(
            CreateEnvelope("bounce") with { SourceNamespace = "source_other_fixture" },
            deduplicator);

        Assert.Equal(TransportNormalizationStatus.Normalized, otherNamespace.Status);
        Assert.Equal(2, deduplicator.Count);
    }

    [Fact]
    public void Event_normalizer_never_invents_a_submission_outcome_for_remote_feedback()
    {
        string[] kinds = ["accepted", "delay", "bounce", "complaint"];
        var normalizer = new DocumentedEventNormalizer(KnownNamespaces);

        foreach (string kind in kinds)
        {
            TransportNormalizationResult result = normalizer.Normalize(CreateEnvelope(kind));

            Assert.Equal(TransportNormalizationStatus.Normalized, result.Status);
            Assert.NotNull(result.Event);
            Assert.Equal(DeliveryProvenanceClass.TransportRemote, result.Event!.ProvenanceClass);
            Assert.Contains(
                result.Event.Type,
                new[]
                {
                    DeliveryEventType.RemoteAccepted,
                    DeliveryEventType.Delay,
                    DeliveryEventType.Bounce,
                    DeliveryEventType.Complaint
                });
            Assert.NotEqual(DeliveryEventType.AcceptedByTransport, result.Event.Type);
            Assert.NotEqual(DeliveryEventType.Unknown, result.Event.Type);
        }
    }

    [Fact]
    public async Task Reconciler_reconciles_unknown_without_authorizing_a_resend()
    {
        var reconciler = new DocumentedReconciler(["attempt_local_fixture"]);

        ReconciliationResult result = await reconciler.ReconcileAsync(
            CreateQuery(SubmissionOutcome.Unknown),
            CancellationToken.None);

        Assert.Equal(ReconciliationStatus.StillUnknown, result.Status);
        Assert.Equal(ReconciliationDisposition.QuarantineUnknown, result.Disposition);
        Assert.False(result.ResendAuthorized);
        Assert.Equal("attempt_local_fixture", result.AttemptId);
    }

    [Fact]
    public async Task Reconciler_records_accepted_and_resend_only_for_proven_transient()
    {
        var reconciler = new DocumentedReconciler(["attempt_local_fixture"]);

        ReconciliationResult accepted = await reconciler.ReconcileAsync(
            CreateQuery(SubmissionOutcome.AcceptedByTransport),
            CancellationToken.None);

        Assert.Equal(ReconciliationStatus.ReconciledAcceptedByTransport, accepted.Status);
        Assert.Equal(ReconciliationDisposition.RecordAccepted, accepted.Disposition);
        Assert.Equal("receipt_local_fixture", accepted.TransportReceiptId);
        Assert.False(accepted.ResendAuthorized);

        ReconciliationResult transient = await reconciler.ReconcileAsync(
            CreateQuery(SubmissionOutcome.NotAcceptedTransient),
            CancellationToken.None);

        Assert.Equal(ReconciliationStatus.ReconciledNotAcceptedTransient, transient.Status);
        Assert.Equal(ReconciliationDisposition.RecordNotAccepted, transient.Disposition);
        Assert.True(transient.ResendAuthorized);

        foreach (SubmissionOutcome outcome in new[]
                 {
                     SubmissionOutcome.NotAcceptedPermanent,
                     SubmissionOutcome.PolicyBlocked
                 })
        {
            ReconciliationResult result = await reconciler.ReconcileAsync(CreateQuery(outcome), CancellationToken.None);
            Assert.Equal(ReconciliationDisposition.RecordNotAccepted, result.Disposition);
            Assert.False(result.ResendAuthorized);
        }
    }

    [Fact]
    public async Task Reconciler_escalates_unmatched_correlation_without_guessing()
    {
        var reconciler = new DocumentedReconciler(["attempt_local_fixture"]);

        ReconciliationResult result = await reconciler.ReconcileAsync(
            CreateQuery(SubmissionOutcome.Unknown, "attempt_unmatched_fixture"),
            CancellationToken.None);

        Assert.Equal(ReconciliationStatus.Unmatched, result.Status);
        Assert.Equal(ReconciliationDisposition.EscalateForReview, result.Disposition);
        Assert.False(result.ResendAuthorized);
        Assert.Equal("attempt_unmatched_fixture", result.AttemptId);
    }

    /// <summary>In-memory queue implementing the documented at-least-once, fenced-lease rules.</summary>
    private sealed class InMemoryDispatchQueue : IDispatchQueue
    {
        private sealed class Entry
        {
            public Entry(string dispatchId, string dispatchKey, string tenantId, string attemptId, string routeVersionId, DateTimeOffset notBefore)
            {
                DispatchId = dispatchId;
                DispatchKey = dispatchKey;
                TenantId = tenantId;
                AttemptId = attemptId;
                RouteVersionId = routeVersionId;
                NotBefore = notBefore;
            }

            public string DispatchId { get; }

            public string DispatchKey { get; }

            public string TenantId { get; }

            public string AttemptId { get; }

            public string RouteVersionId { get; }

            public DateTimeOffset NotBefore { get; }

            public bool Completed { get; set; }

            public DispatchLease? Lease { get; set; }
        }

        private readonly List<Entry> _entries = [];

        private readonly Dictionary<string, Entry> _byKey = new(StringComparer.Ordinal);

        private long _nextFencingToken;

        public int PendingCount => _entries.Count(entry => !entry.Completed && entry.Lease is null);

        public int CompletedCount => _entries.Count(entry => entry.Completed);

        public Task<DispatchEnqueueResult> EnqueueAsync(
            DispatchEnqueueRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.DispatchKey))
            {
                return Task.FromResult(new DispatchEnqueueResult
                {
                    Status = DispatchEnqueueStatus.Rejected,
                    DispatchId = string.Empty,
                    Reason = "dispatch_key is required"
                });
            }

            if (_byKey.TryGetValue(request.DispatchKey, out Entry? existing))
            {
                return Task.FromResult(new DispatchEnqueueResult
                {
                    Status = DispatchEnqueueStatus.AlreadyEnqueued,
                    DispatchId = existing.DispatchId
                });
            }

            Entry entry = new("dispatch_" + (_entries.Count + 1).ToString("000"), request.DispatchKey, request.TenantId, request.AttemptId, request.RouteVersionId, request.NotBefore);
            _entries.Add(entry);
            _byKey[request.DispatchKey] = entry;

            return Task.FromResult(new DispatchEnqueueResult
            {
                Status = DispatchEnqueueStatus.Enqueued,
                DispatchId = entry.DispatchId
            });
        }

        public Task<DispatchClaimResult> ClaimAsync(
            string tenantId,
            string leaseOwner,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken)
        {
            Entry? candidate = _entries.FirstOrDefault(entry =>
                entry.TenantId == tenantId
                && !entry.Completed
                && entry.Lease is null
                && entry.NotBefore <= DateTimeOffset.UtcNow);

            if (candidate is null)
            {
                return Task.FromResult(new DispatchClaimResult
                {
                    Status = DispatchClaimStatus.LeaseUnavailable,
                    Reason = "no claimable dispatch"
                });
            }

            DispatchLease lease = new()
            {
                DispatchId = candidate.DispatchId,
                LeaseId = "lease_" + (++_nextFencingToken).ToString("000"),
                FencingToken = _nextFencingToken,
                AttemptId = candidate.AttemptId,
                RouteVersionId = candidate.RouteVersionId,
                ExpiresAt = DateTimeOffset.UtcNow.Add(leaseDuration)
            };

            candidate.Lease = lease;

            return Task.FromResult(new DispatchClaimResult
            {
                Status = DispatchClaimStatus.Claimed,
                Lease = lease
            });
        }

        public Task<DispatchCompletionResult> CompleteAsync(
            DispatchCompletionRequest request,
            CancellationToken cancellationToken)
        {
            Entry? entry = _entries.FirstOrDefault(candidate => candidate.DispatchId == request.DispatchId);

            if (entry is null)
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.Rejected,
                    DispatchId = request.DispatchId,
                    Reason = "dispatch is not known to the queue"
                });
            }

            if (entry.Completed)
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.AlreadyCompleted,
                    DispatchId = request.DispatchId
                });
            }

            if (entry.Lease is null
                || !string.Equals(entry.Lease.LeaseId, request.LeaseId, StringComparison.Ordinal)
                || entry.Lease.FencingToken != request.FencingToken)
            {
                return Task.FromResult(new DispatchCompletionResult
                {
                    Status = DispatchCompletionStatus.LeaseFenced,
                    DispatchId = request.DispatchId,
                    Reason = "lease is stale or already released"
                });
            }

            entry.Completed = true;
            entry.Lease = null;

            return Task.FromResult(new DispatchCompletionResult
            {
                Status = DispatchCompletionStatus.Recorded,
                DispatchId = request.DispatchId
            });
        }
    }

    /// <summary>Normalizer implementing the documented kind mapping and quarantine rules.</summary>
    private sealed class DocumentedEventNormalizer : ITransportEventNormalizer
    {
        private static readonly Dictionary<string, DeliveryEventType> Kinds = new(StringComparer.Ordinal)
        {
            ["accepted"] = DeliveryEventType.RemoteAccepted,
            ["delay"] = DeliveryEventType.Delay,
            ["bounce"] = DeliveryEventType.Bounce,
            ["complaint"] = DeliveryEventType.Complaint
        };

        private readonly HashSet<string> _knownNamespaces;

        public DocumentedEventNormalizer(IEnumerable<string> knownNamespaces) =>
            _knownNamespaces = new HashSet<string>(knownNamespaces, StringComparer.Ordinal);

        public TransportNormalizationResult Normalize(TransportFeedbackEnvelope envelope)
        {
            try
            {
                TransportFeedbackEnvelope.Invariants.Validate(envelope);
            }
            catch (ArgumentException)
            {
                return Rejected("malformed_event");
            }

            if (!_knownNamespaces.Contains(envelope.SourceNamespace))
            {
                return Quarantine(envelope, "unknown_source_namespace");
            }

            if (!Kinds.TryGetValue(envelope.Kind, out DeliveryEventType type))
            {
                return Quarantine(envelope, "malformed_event");
            }

            DeliveryEvent deliveryEvent = Create(envelope, type, quarantined: false, reason: null);

            try
            {
                DeliveryEventInvariants.Validate(deliveryEvent);
            }
            catch (ArgumentException)
            {
                return Quarantine(envelope, "malformed_event");
            }

            return new TransportNormalizationResult { Status = TransportNormalizationStatus.Normalized, Event = deliveryEvent };
        }

        public TransportNormalizationResult Normalize(
            TransportFeedbackEnvelope envelope,
            DeliveryEventDeduplicator deduplicator)
        {
            TransportNormalizationResult first = Normalize(envelope);

            if (first.Status != TransportNormalizationStatus.Normalized || first.Event is null)
            {
                return first;
            }

            return deduplicator.TryAdd(first.Event)
                ? first
                : new TransportNormalizationResult
                {
                    Status = TransportNormalizationStatus.Duplicate,
                    Reason = "duplicate_source_event"
                };
        }

        private static DeliveryEvent Create(
            TransportFeedbackEnvelope envelope,
            DeliveryEventType type,
            bool quarantined,
            string? reason) =>
            new()
            {
                EventId = $"evt_{envelope.SourceNamespace}_{envelope.SourceEventId}",
                TenantId = envelope.TenantId,
                MessageId = envelope.MessageId,
                RecipientId = envelope.RecipientId,
                AttemptId = envelope.AttemptId,
                RouteVersionId = envelope.RouteVersionId,
                Type = type,
                OccurredAt = envelope.OccurredAt,
                ObservedAt = envelope.OccurredAt,
                ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
                SourceNamespace = envelope.SourceNamespace,
                SourceEventId = envelope.SourceEventId,
                Quarantined = quarantined,
                QuarantineReason = reason,
                RawEventRef = envelope.RawEventRef
            };

        private TransportNormalizationResult Quarantine(TransportFeedbackEnvelope envelope, string reason) =>
            new()
            {
                Status = TransportNormalizationStatus.Quarantined,
                Reason = reason,
                Event = Create(envelope, DeliveryEventType.Unknown, quarantined: true, reason)
            };

        private static TransportNormalizationResult Rejected(string reason) =>
            new() { Status = TransportNormalizationStatus.Rejected, Reason = reason };
    }

    /// <summary>Reconciler implementing the documented unknown-first, no-blind-resend rules.</summary>
    private sealed class DocumentedReconciler : ITransportReconciler
    {
        private readonly HashSet<string> _knownAttempts;

        public DocumentedReconciler(IEnumerable<string> knownAttempts) =>
            _knownAttempts = new HashSet<string>(knownAttempts, StringComparer.Ordinal);

        public Task<ReconciliationResult> ReconcileAsync(
            ReconciliationQuery query,
            CancellationToken cancellationToken) =>
            Task.FromResult(!_knownAttempts.Contains(query.AttemptId)
                ? new ReconciliationResult
                {
                    Status = ReconciliationStatus.Unmatched,
                    Disposition = ReconciliationDisposition.EscalateForReview,
                    AttemptId = query.AttemptId,
                    TransportInstanceId = query.TransportInstanceId,
                    Reason = "unmatched_correlation",
                    ResendAuthorized = false
                }
                : query.ObservedOutcome switch
                {
                    SubmissionOutcome.AcceptedByTransport when !string.IsNullOrWhiteSpace(query.TransportReceiptId)
                        => new ReconciliationResult
                        {
                            Status = ReconciliationStatus.ReconciledAcceptedByTransport,
                            Disposition = ReconciliationDisposition.RecordAccepted,
                            AttemptId = query.AttemptId,
                            TransportInstanceId = query.TransportInstanceId,
                            TransportReceiptId = query.TransportReceiptId,
                            Reason = "handoff_proven_accepted",
                            ResendAuthorized = false
                        },
                    SubmissionOutcome.NotAcceptedTransient
                        => new ReconciliationResult
                        {
                            Status = ReconciliationStatus.ReconciledNotAcceptedTransient,
                            Disposition = ReconciliationDisposition.RecordNotAccepted,
                            AttemptId = query.AttemptId,
                            TransportInstanceId = query.TransportInstanceId,
                            Reason = "proven_preacceptance_transient",
                            ResendAuthorized = true
                        },
                    SubmissionOutcome.NotAcceptedPermanent
                        => new ReconciliationResult
                        {
                            Status = ReconciliationStatus.ReconciledNotAcceptedPermanent,
                            Disposition = ReconciliationDisposition.RecordNotAccepted,
                            AttemptId = query.AttemptId,
                            TransportInstanceId = query.TransportInstanceId,
                            Reason = "proven_permanent_non_acceptance",
                            ResendAuthorized = false
                        },
                    SubmissionOutcome.PolicyBlocked
                        => new ReconciliationResult
                        {
                            Status = ReconciliationStatus.ReconciledPolicyBlocked,
                            Disposition = ReconciliationDisposition.RecordNotAccepted,
                            AttemptId = query.AttemptId,
                            TransportInstanceId = query.TransportInstanceId,
                            Reason = "policy_blocked_before_handoff",
                            ResendAuthorized = false
                        },
                    _ => new ReconciliationResult
                    {
                        Status = ReconciliationStatus.StillUnknown,
                        Disposition = ReconciliationDisposition.QuarantineUnknown,
                        AttemptId = query.AttemptId,
                        TransportInstanceId = query.TransportInstanceId,
                        Reason = "handoff_ambiguous_no_evidence",
                        ResendAuthorized = false
                    }
                });
    }
}