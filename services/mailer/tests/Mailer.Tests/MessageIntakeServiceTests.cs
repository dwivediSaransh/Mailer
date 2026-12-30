#pragma warning disable xUnit2013 // focused assertions on collection counts are intentional here
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Templates;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for <see cref="MessageIntakeService"/>: sender authorization against the
/// server-issued scope, recipient and request bounds, expiry resolution, template resolution and
/// rendering, the canonical hash, the quota reservation, the atomic commit as the acknowledgment
/// point and the failure mapping for every rejection path. No database and no live transport: the
/// ports are fakes that record calls and can deny or fail on demand.
/// </summary>
public sealed class MessageIntakeServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KeyRetention = Now.AddHours(24);
    private static readonly IntakeLimits Limits = IntakeLimits.Default;

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create("tenant-a"),
        AppId.Create("app-a"),
        StreamId.Create("transactional"));

    private static readonly Scope OtherScope = Scope.Create(
        TenantId.Create("tenant-b"),
        AppId.Create("app-b"),
        StreamId.Create("transactional"));

    private readonly FakeSenderLookup _senders = new();
    private readonly FakeQuota _quota = new();
    private readonly FakeStore _store = new();
    private readonly FakeTemplateReader _templates = new();
    private readonly MessageIntakeService _service;

    public MessageIntakeServiceTests()
    {
        _templates.Published = PublishTemplate(Scope, "welcome", 1, "Hello {{name}}");
        _templates.Schema = TemplateVariableSchema.Create(
            new[] { TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 100) });

        _service = new MessageIntakeService(
            _senders,
            _store,
            _quota,
            _templates,
            new RenderSnapshotService(),
            Limits,
            RecipientValidationMode.Local);
    }

    [Fact]
    public async Task Accept_Commits_Before_Reporting_And_Reserves_Quota_For_The_Recipient_Count()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key-accept", Request("key-accept", "Ada"));

        Assert.True(outcome.IsAccepted);
        Assert.Equal(IntakeDecision.Accepted, outcome.Decision);
        Assert.NotEqual(Guid.Empty, outcome.MessageId);
        Assert.Equal(64, outcome.ContentHash.Length);
        Assert.Equal(202, outcome.StatusCode);
        Assert.Null(outcome.Failure);

        Assert.Single(_store.Submissions);
        Assert.Single(_quota.Reservations);
        Assert.Equal(1, _quota.Reservations[0].ReservedUnits);
        Assert.Equal("intake:tenant-a:app-a:transactional:key-accept", _quota.Reservations[0].ReservationKey);
        Assert.Single(_store.Order);
        Assert.Single(_quota.Order);
        Assert.True(_store.Order.IndexOf("commit") >= 0);
        Assert.Equal(1, _store.Order.Count(x => x == "commit"));

        // The committed message carries the rendered request and the resolved default expiry.
        Message committed = _store.LastCommand!.Message;
        Assert.Equal("welcome", committed.TemplateId);
        Assert.Equal(1, committed.TemplateVersion);
        Assert.Equal("Ada", committed.Variables["name"]);
        Assert.Equal(Now, committed.CreatedAt);
        Assert.Equal(Now.Add(Limits.DefaultExpiry), committed.ExpiresAt);
        Assert.Single(committed.Recipients);
        Assert.Equal("ada@example.com", committed.Recipients[0].Address);
        Assert.Equal(outcome.ContentHash, committed.ContentHash);
    }

    [Fact]
    public async Task Replay_Same_Key_And_Content_Is_Duplicate_With_The_Original_Id_And_No_New_Reservation()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        MessageIntakeDto request = Request("key-replay", "Ada");

        IntakeOutcome first = await Submit("key-replay", request);
        IntakeOutcome second = await Submit("key-replay", request);

        Assert.True(first.IsAccepted);
        Assert.True(second.IsAccepted);
        Assert.Equal(IntakeDecision.Duplicate, second.Decision);
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Single(_store.Submissions, submission => submission.Result.Decision == IntakeDecision.Accepted);
        Assert.Equal(2, _store.Submissions.Count);
        Assert.Single(_quota.Reservations);
    }

    [Fact]
    public async Task Same_Key_With_Different_Content_Is_409_Conflict_With_The_Stored_Hash()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome first = await Submit("key-conflict", Request("key-conflict", "Ada"));
        IntakeOutcome conflict = await Submit("key-conflict", Request("key-conflict", "Grace"));

        Assert.True(first.IsAccepted);
        Assert.True(conflict.IsConflict);
        Assert.Equal(IntakeDecision.Conflict, conflict.Decision);
        Assert.Equal(first.MessageId, conflict.MessageId);
        Assert.Equal(first.ContentHash, conflict.ContentHash);
        Assert.Equal(409, conflict.StatusCode);
        Assert.Equal(MessageIntakeService.IdempotencyConflictProblemType, conflict.ProblemType);
        Assert.Equal(IntakeFailureKind.IdempotencyConflict, conflict.Failure!.Kind);
        Assert.Contains(first.ContentHash, conflict.Failure.Detail);
        Assert.False(conflict.IsAccepted);
        Assert.Single(_store.Submissions, submission => submission.Result.Decision == IntakeDecision.Accepted);
    }

    [Fact]
    public async Task Malformed_Idempotency_Key_Is_Rejected_Before_Any_Quota_Reservation()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key with space", Request("key with space", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.InvalidRequest, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Equal("urn:mailer:problem:invalid-request", outcome.ProblemType);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
        Assert.Empty(_quota.Order);
    }

    [Fact]
    public async Task Overlong_Idempotency_Key_Is_Rejected_Before_Any_Quota_Reservation()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        string overlong = new string('a', 129);

        IntakeOutcome outcome = await Submit(overlong, Request(overlong, "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.InvalidRequest, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Contains("128", outcome.Failure.Detail);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
        Assert.Empty(_quota.Order);
    }

    [Fact]
    public async Task Maximum_Length_Idempotency_Key_Is_Accepted_And_Reserved()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        string key = new string('a', 128);

        IntakeOutcome outcome = await Submit(key, Request(key, "Ada"));

        Assert.True(outcome.IsAccepted);
        Assert.Single(_quota.Reservations);
        Assert.Equal($"intake:tenant-a:app-a:transactional:{key}", _quota.Reservations[0].ReservationKey);
    }

    [Fact]
    public async Task Padded_Recipient_Is_Normalized_And_Hash_Matches_The_Stored_Content()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key-padded", Request("key-padded", "Ada", "  ada@example.com  "));

        Assert.True(outcome.IsAccepted);
        Assert.Equal(202, outcome.StatusCode);

        Message committed = _store.LastCommand!.Message;
        Assert.Single(committed.Recipients);
        Assert.Equal("ada@example.com", committed.Recipients[0].Address);
        Assert.Equal(outcome.ContentHash, committed.ContentHash);
        // The canonical (transport dedupe) digest is computed over trimmed addresses, so a
        // padded request hashes identically to its unpadded form; the stored content hash is
        // the commit's message hash and matches the outcome asserted above.
        Assert.Equal(
            MessageIntakeService.ComputeCanonicalHash(Request("key-padded", "Ada", "ada@example.com")),
            MessageIntakeService.ComputeCanonicalHash(Request("key-padded", "Ada", "  ada@example.com  ")));
    }

    [Fact]
    public void Canonical_Hash_Is_Order_Insensitive_And_Changes_With_Content()
    {
        string baseHash = MessageIntakeService.ComputeCanonicalHash(
            Request("key-hash", "Ada", "ada@example.com", "bob@example.com"));
        string reordered = MessageIntakeService.ComputeCanonicalHash(
            Request("key-hash", "Ada", "bob@example.com", "ada@example.com"));
        string changed = MessageIntakeService.ComputeCanonicalHash(
            Request("key-hash", "Grace", "ada@example.com", "bob@example.com"));

        Assert.Equal(baseHash, reordered);
        Assert.NotEqual(baseHash, changed);
        Assert.Equal(64, baseHash.Length);
        Assert.Equal(baseHash, baseHash.ToLowerInvariant());
    }

    [Fact]
    public async Task Unknown_Sender_Is_Unauthenticated_And_Commits_Nothing()
    {
        IntakeOutcome outcome = await Submit("key-auth", Request("key-auth", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.UnauthenticatedSender, outcome.Failure!.Kind);
        Assert.Equal(401, outcome.StatusCode);
        Assert.Equal("urn:mailer:problem:unauthenticated", outcome.ProblemType);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Foreign_Sender_Is_Forbidden_And_Commits_Nothing()
    {
        _senders.Add("sender-1", SenderIdentity.Create(OtherScope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key-foreign", Request("key-foreign", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.ForbiddenSender, outcome.Failure!.Kind);
        Assert.Equal(403, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Unverified_Sender_Is_Unauthenticated_And_Commits_Nothing()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Unverified, "unverified"));

        IntakeOutcome outcome = await Submit("key-unverified", Request("key-unverified", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.UnauthenticatedSender, outcome.Failure!.Kind);
        Assert.Equal(401, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
    }

    [Fact]
    public async Task Header_Injection_Recipient_Is_Rejected_Before_Any_Commit()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit(
            "key-injection", Request("key-injection", "Ada", "ada@example.com\r\nBcc: bob@example.com"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.RecipientInjection, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Too_Many_Recipients_Is_Rejected_Before_Any_Commit()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        string[] addresses = Enumerable.Range(0, 11).Select(index => $"u{index}@example.com").ToArray();

        IntakeOutcome outcome = await Submit("key-many", Request("key-many", "Ada", addresses));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.RecipientLimitExceeded, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Expired_Request_Is_Rejected_Before_Any_Commit()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key-expired", Request("key-expired", "Ada", Now.AddMinutes(-1), "ada@example.com"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.Expired, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Expiry_Beyond_Maximum_Window_Is_Rejected_Before_Any_Commit()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit(
            "key-toolong", Request("key-toolong", "Ada", Now.AddHours(IntakeLimits.MaxExpiryHours + 1), "ada@example.com"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.ExpiryTooLong, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Quota_Exhaustion_Returns_429_With_Retry_After_And_Commits_Nothing()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        _quota.Deny = true;

        IntakeOutcome outcome = await Submit("key-quota", Request("key-quota", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.QuotaExceeded, outcome.Failure!.Kind);
        Assert.Equal(429, outcome.StatusCode);
        Assert.Equal(30, outcome.RetryAfterSeconds);
        Assert.Equal("urn:mailer:problem:rate-limited", outcome.ProblemType);
        Assert.Empty(_store.Submissions);
        Assert.Single(_quota.Reservations);
    }

    [Fact]
    public async Task Missing_Template_Is_Unprocessable_And_Commits_Nothing()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        _templates.Published = null;

        IntakeOutcome outcome = await Submit("key-notemplate", Request("key-notemplate", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.TemplateNotFound, outcome.Failure!.Kind);
        Assert.Equal(422, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
    }

    [Theory]
    [InlineData("tenant-b", "app-a", "transactional", "welcome", 1)]
    [InlineData("tenant-a", "app-b", "transactional", "welcome", 1)]
    [InlineData("tenant-a", "app-a", "marketing", "welcome", 1)]
    [InlineData("tenant-a", "app-a", "transactional", "other-template", 1)]
    [InlineData("tenant-a", "app-a", "transactional", "Welcome", 1)]
    [InlineData("tenant-a", "app-a", "transactional", "welcome", 2)]
    public async Task Mismatched_Template_Resolves_As_Missing_Without_Read_Or_Write_Side_Effects(
        string tenant, string app, string stream, string templateId, int version)
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        var templateScope = Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));
        _templates.Published = PublishTemplate(templateScope, templateId, version, "Hello {{name}}");

        IntakeOutcome outcome = await Submit("key-template-mismatch", Request("key-template-mismatch", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.TemplateNotFound, outcome.Failure!.Kind);
        Assert.Equal(422, outcome.StatusCode);
        Assert.Equal("urn:mailer:problem:template-not-found", outcome.ProblemType);
        Assert.Equal("Template 'welcome' version 1 does not exist.", outcome.Failure.Detail);
        Assert.Equal(0, _templates.SchemaLookupCount);
        Assert.Empty(_quota.Reservations);
        Assert.Empty(_store.Submissions);
    }

    [Fact]
    public async Task Matching_Draft_Keeps_The_Not_Published_Response()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        var definition = TemplateDefinition.Create("welcome", Scope, Now.AddMinutes(-5));
        _templates.Published = TemplateVersion.CreateDraft(definition, 1, "Hello {{name}}", Now.AddMinutes(-4));

        IntakeOutcome outcome = await Submit("key-template-draft", Request("key-template-draft", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.TemplateNotPublished, outcome.Failure!.Kind);
        Assert.Equal(422, outcome.StatusCode);
        Assert.Equal(0, _templates.SchemaLookupCount);
        Assert.Empty(_quota.Reservations);
        Assert.Empty(_store.Submissions);
    }

    [Fact]
    public async Task Template_Render_Failure_Is_Unprocessable_And_Commits_Nothing()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await Submit("key-render", Request("key-render", "javascript:alert(1)"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.TemplateRenderFailed, outcome.Failure!.Kind);
        Assert.Equal(422, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
    }

    [Fact]
    public async Task Commit_Failure_Is_Not_Reported_As_Accepted()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));
        _store.FailWith = new InvalidOperationException("commit exploded");

        IntakeOutcome outcome = await Submit("key-commit", Request("key-commit", "Ada"));

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.CommitFailed, outcome.Failure!.Kind);
        Assert.Equal(503, outcome.StatusCode);
        Assert.False(outcome.IsAccepted);
        Assert.Empty(_store.Submissions);
    }

    [Fact]
    public async Task Expired_Key_Retention_Is_Rejected_Before_Any_Commit_Or_Reservation()
    {
        _senders.Add("sender-1", SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"));

        IntakeOutcome outcome = await _service.SubmitAsync(
            Request("key-oldkey", "Ada"),
            RequestScope.FromServerGrant(Scope),
            "key-oldkey",
            Now.AddSeconds(-1),
            Now);

        Assert.True(outcome.IsRejected);
        Assert.Equal(IntakeFailureKind.InvalidRequest, outcome.Failure!.Kind);
        Assert.Equal(400, outcome.StatusCode);
        Assert.Empty(_store.Submissions);
        Assert.Empty(_quota.Reservations);
        Assert.Empty(_quota.Order);
    }

    private Task<IntakeOutcome> Submit(string key, MessageIntakeDto request) =>
        _service.SubmitAsync(request, RequestScope.FromServerGrant(Scope), key, KeyRetention, Now);

    private static MessageIntakeDto Request(string key, string name, params string[] addresses) => Request(
        key,
        name,
        (DateTimeOffset?)null,
        addresses.Length == 0 ? new[] { "ada@example.com" } : addresses);

    private static MessageIntakeDto Request(
        string key,
        string name,
        DateTimeOffset? expiresAt,
        params string[] addresses) => new()
    {
        SenderIdentityId = "sender-1",
        TemplateId = "welcome",
        TemplateVersion = 1,
        ExpiresAt = expiresAt,
        Variables = new Dictionary<string, string> { ["name"] = name },
        Recipients = addresses.Select(address => new MessageRecipientDto { Address = address }).ToList(),
    };


    private static TemplateVersion PublishTemplate(Scope scope, string templateId, int version, string content)
    {
        TemplateDefinition definition = TemplateDefinition.Create(templateId, scope, Now.AddMinutes(-5));
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, version, content, Now.AddMinutes(-5));
        return TemplateVersion.Publish(draft, "admin", scope, Now.AddMinutes(-4));
    }

    private sealed class FakeSenderLookup : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities = new(StringComparer.Ordinal);

        public void Add(string key, SenderIdentity identity) => _identities[key] = identity;

        public bool TryGet(string? senderIdentityId, out SenderIdentity identity)
        {
            if (senderIdentityId is not null && _identities.TryGetValue(senderIdentityId, out SenderIdentity found))
            {
                identity = found;
                return true;
            }

            identity = default;
            return false;
        }
    }

    private sealed class FakeQuota : IIntakeQuota
    {
        public List<QuotaReservationResult> Reservations { get; } = new();
        public List<string> Order { get; } = new();
        public bool Deny { get; set; }

        private readonly Dictionary<string, QuotaReservationResult> _byKey = new(StringComparer.Ordinal);

        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Order.Add("quota");
            if (_byKey.TryGetValue(reservationKey, out QuotaReservationResult? existing))
            {
                return Task.FromResult(existing with { Decision = QuotaReservationDecision.Duplicate });
            }

            QuotaReservationResult result = Deny
                ? new QuotaReservationResult(Guid.Empty, reservationKey, 0, 99, 100, QuotaReservationDecision.Denied)
                : new QuotaReservationResult(
                    Guid.NewGuid(),
                    reservationKey,
                    units,
                    100 + units,
                    1000,
                    QuotaReservationDecision.Granted);
            Reservations.Add(result);
            _byKey[reservationKey] = result;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeStore : IIntakeStore
    {
        private readonly Dictionary<string, IntakeResult> _byKey = new(StringComparer.Ordinal);

        public List<(IntakeCommand Command, IntakeResult Result)> Submissions { get; } = new();
        public List<string> Order { get; } = new();
        public InvalidOperationException? FailWith { get; set; }

        public IntakeCommand? LastCommand => Submissions.Count == 0 ? null : Submissions[^1].Command;

        public Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            Order.Add("commit");
            if (FailWith is not null)
            {
                throw FailWith;
            }

            Submissions.Add((command, default!));
            if (_byKey.TryGetValue(command.IdempotencyKey, out IntakeResult? existing))
            {
                IntakeDecision decision = existing.ContentHash == command.Message.ContentHash
                    ? IntakeDecision.Duplicate
                    : IntakeDecision.Conflict;
                IntakeResult result = new(existing.MessageId, existing.ContentHash, command.Now, decision);
                Submissions[^1] = (command, result);
                return Task.FromResult(result);
            }

            IntakeResult created = new(command.Message.Id, command.Message.ContentHash, command.Now, IntakeDecision.Accepted);
            _byKey[command.IdempotencyKey] = created;
            Submissions[^1] = (command, created);
            return Task.FromResult(created);
        }
    }

    private sealed class FakeTemplateReader : ITemplateVersionReader
    {
        public TemplateVersion? Published { get; set; }
        public TemplateVariableSchema? Schema { get; set; }
        public int SchemaLookupCount { get; private set; }

        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Published);

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default)
        {
            SchemaLookupCount++;
            return Task.FromResult(Schema);
        }
    }
}
