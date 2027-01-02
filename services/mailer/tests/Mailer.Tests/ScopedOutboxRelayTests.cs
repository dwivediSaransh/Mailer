using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Mailer.Application.Routing;
using Mailer.Application.Templates;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Infrastructure;
using Mailer.Feedback.Worker;
using Mailer.Persistence.PostgreSql;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Mailer.Transport.Ses;
using Mailer.Worker;
using Mailer.Worker.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Dispatch = Mailer.Application.Dispatch;
using TemplateDomain = Mailer.Domain.Templates;

namespace Mailer.Tests;

public sealed class ScopedOutboxRelayTests(IntakeMigrationFixture fixture)
    : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 20, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    private static readonly Scope Scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
    private static readonly RouteVersionId Route = RouteVersionId.Create("scoped-v1");
    private static readonly Guid SenderId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public async Task InitializeAsync()
    {
        if (!await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_attempt_leases') IS NOT NULL"))
        {
            await fixture.ExecuteAsync(fixture.ReadMigration("005_attempt_lease.sql"));
            await fixture.ExecuteAsync(fixture.ReadMigration("007_events.sql"));
        }

        if (!await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_outbox_route_assignments') IS NOT NULL"))
        {
            foreach (string migration in new[]
            {
                "007_outbox_claim_fence.sql", "010_retention_audit.sql", "022_route_versions.sql",
                "023_rendered_payload_message_scope.sql", "024_message_sender_bindings.sql", "025_outbox_route_assignments.sql"
            })
            {
                await fixture.ExecuteAsync(fixture.ReadMigration(migration));
            }
        }

        if (!await fixture.ScalarAsync<bool>("""
            SELECT EXISTS (
                SELECT 1
                FROM pg_catalog.pg_attribute a
                JOIN pg_catalog.pg_class c ON c.oid = a.attrelid
                WHERE c.oid = to_regclass('mailer_attempt_leases')
                  AND a.attname = 'submit_fenced_at'
                  AND NOT a.attisdropped
            )
            """))
        {
            await fixture.ExecuteAsync(fixture.ReadMigration("026_attempt_submit_fence.sql"));
        }

        if (!await fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_suppressions') IS NOT NULL"))
        {
            await fixture.ExecuteAsync(fixture.ReadMigration("008_suppression.sql"));
            await fixture.ExecuteAsync(fixture.ReadMigration("017_suppression_mutations.sql"));
        }

        await fixture.ResetAsync();
        await fixture.ExecuteAsync("""
            INSERT INTO mailer_applications (tenant_id, app_id, created_at) VALUES ('acme', 'marketing', now());
            INSERT INTO mailer_streams (tenant_id, app_id, stream_id, created_at)
            VALUES ('acme', 'marketing', 'transactional', now()), ('acme', 'billing', 'alerts', now());
            """);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ScopedPassCommitsThePinBeforeEnqueueAndCompletesOnlyAfterAck()
    {
        var foreignApp = Scope.Create(Scope.Tenant, AppId.Create("marketing"), Scope.Stream);
        var foreignStream = Scope.Create(Scope.Tenant, Scope.App, StreamId.Create("alerts"));
        var foreignAppRow = await SeedDispatchAsync(foreignApp, Now.AddMinutes(-4));
        var foreignStreamRow = await SeedDispatchAsync(foreignStream, Now.AddMinutes(-3));
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();

        var queue = new RecordingQueue(async request =>
        {
            Assert.Equal(own.DispatchId.ToString("N"), request.AttemptId);
            Assert.Equal(own.MessageId.ToString("N"), request.MessageId);
            Assert.Equal(own.RecipientId.ToString("N"), request.RecipientId);
            Assert.Equal(Scope.Tenant.Value, request.TenantId);
            Assert.Equal(Route.Value, request.RouteVersionId);
            Assert.Equal(Now, request.NotBefore);
            Assert.Equal(64, request.ContentHash.Length);
            Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
            Assert.Equal(Route, await PinnedAsync(own.DispatchId));
            return DispatchEnqueueStatus.Enqueued;
        });

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.True(result.Published);
        Assert.True(result.Completed);
        Assert.Single(queue.Requests);
        Assert.Equal((int)OutboxState.Sent, await StateAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.Pending, await StateAsync(foreignAppRow.DispatchId));
        Assert.Equal((int)OutboxState.Pending, await StateAsync(foreignStreamRow.DispatchId));
    }

    [Fact]
    public async Task RefusedPinDoesNotEnqueueOrCompleteTheLease()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync(enabled: false);
        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.Enqueued));

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Contains(own.DispatchId.ToString("D"), result.Reason);
        Assert.Empty(queue.Requests);
        Assert.Null(await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
    }

    [Fact]
    public async Task BrokerRefusalPreservesTheLeaseAndTheRoutePin()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();
        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));

        var result = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.False(result.Published);
        Assert.False(result.Completed);
        Assert.Single(queue.Requests);
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
    }

    [Fact]
    public async Task AcknowledgementAfterTheLeaseDeadlineDoesNotCompleteOrRequeueTheDispatch()
    {
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedRouteAsync();
        var clock = new ManualClock();
        var queue = new RecordingQueue(_ =>
        {
            clock.Advance(Lease + TimeSpan.FromSeconds(1));
            return Task.FromResult(DispatchEnqueueStatus.Enqueued);
        });
        var relay = CreateRelay(queue, clock);

        var result = await relay.RunOnceAsync(Now);
        Assert.True(result.Published);
        Assert.False(result.Completed);
        Assert.NotNull(result.Claim);
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
        Assert.False((await relay.RunOnceAsync(Now + Lease + TimeSpan.FromSeconds(1))).Published);
        Assert.Single(queue.Requests);
    }

    [Fact]
    public async Task PinnedDispatchPayloadReaderLoadsRelayAttemptAndFrozenRenderIgnoringBrokerDispatchId()
    {
        var provider = new EphemeralDataProtectionProvider();
        var rendered = CreateRenderedSnapshot(Scope);
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-2), bindSender: true);
        await SeedProtectedPayloadAsync(Scope, own.MessageId, rendered, provider, Scope, Now.AddMinutes(-2));
        var other = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedProtectedPayloadAsync(Scope, other.MessageId, rendered, provider, Scope, Now.AddMinutes(-1));
        await SeedRouteAsync();

        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));
        var relayResult = await CreateRelay(queue).RunOnceAsync(Now);
        Assert.False(relayResult.Published);
        var request = Assert.Single(queue.Requests);
        Assert.Equal(own.DispatchId.ToString("N"), request.AttemptId);

        var lease = new DispatchLease
        {
            DispatchId = other.DispatchId.ToString("N"),
            LeaseId = "broker-lease-1",
            FencingToken = 1,
            AttemptId = request.AttemptId,
            RouteVersionId = request.RouteVersionId,
            ExpiresAt = Now + Lease
        };

        var reader = CreatePayloadReader(new ContextFactory(fixture), provider);
        var payload = await reader.ReadAsync(lease, Scope, Now.AddSeconds(1));

        Assert.NotNull(payload);
        Assert.Equal(own.DispatchId, payload.Dispatch.DispatchId);
        Assert.Equal(own.MessageId, payload.Dispatch.MessageId);
        Assert.Equal(own.RecipientId, payload.Dispatch.RecipientId);
        Assert.Equal(SenderId, payload.Dispatch.SenderId);
        Assert.Equal(Route, payload.Dispatch.RouteVersion);
        Assert.Equal("recipient@fixture.invalid", payload.Dispatch.RecipientAddress);
        Assert.Equal(rendered.PlainText, payload.Render.PlainText);
        Assert.Equal(rendered.HtmlText, payload.Render.Html);
        Assert.Equal("welcome", payload.Render.TemplateId);

        string formatted = payload.ToString();
        Assert.DoesNotContain("recipient@fixture.invalid", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(rendered.PlainText, formatted, StringComparison.Ordinal);
        Assert.DoesNotContain(rendered.HtmlText, formatted, StringComparison.Ordinal);

        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
        Assert.Single(queue.Requests);
    }

    [Fact]
    public async Task PinnedDispatchPayloadReaderRejectsMalformedAndExpiredLeasesBeforeReading()
    {
        var countingContexts = new CountingContextFactory(new ContextFactory(fixture));
        var spyProvider = new CountingDataProtectionProvider(new EphemeralDataProtectionProvider());
        var reader = CreatePayloadReader(countingContexts, spyProvider);
        var validLease = new DispatchLease
        {
            DispatchId = "broker-1",
            LeaseId = "lease-1",
            FencingToken = 1,
            AttemptId = Guid.NewGuid().ToString("N"),
            RouteVersionId = Route.Value,
            ExpiresAt = Now + Lease
        };

        await Assert.ThrowsAsync<ArgumentNullException>(() => reader.ReadAsync(null!, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease, default, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease, Scope, default));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { DispatchId = " " }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { LeaseId = "" }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { FencingToken = 0 }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { AttemptId = Guid.NewGuid().ToString("D") }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { AttemptId = Guid.Empty.ToString("N") }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { AttemptId = "not-a-uuid" }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { RouteVersionId = "invalid-" }, Scope, Now));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync(validLease with { ExpiresAt = default }, Scope, Now));

        Assert.Null(await reader.ReadAsync(validLease with { ExpiresAt = Now }, Scope, Now));
        Assert.Null(await reader.ReadAsync(validLease with { ExpiresAt = Now.AddSeconds(-1) }, Scope, Now));
        Assert.Equal(0, countingContexts.Calls);
        Assert.Equal(0, spyProvider.UnprotectCalls);
    }

    [Fact]
    public async Task PinnedDispatchPayloadReaderRejectsWrongScopeWrongRouteAndMissingPinBeforeDecryption()
    {
        var innerProvider = new EphemeralDataProtectionProvider();
        var spyProvider = new CountingDataProtectionProvider(innerProvider);
        var rendered = CreateRenderedSnapshot(Scope);
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-2), bindSender: true);
        await SeedProtectedPayloadAsync(Scope, own.MessageId, rendered, innerProvider, Scope, Now.AddMinutes(-2));
        await SeedRouteAsync();

        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));
        await CreateRelay(queue).RunOnceAsync(Now);
        var request = Assert.Single(queue.Requests);

        var unpinned = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await using (var context = fixture.CreateContext())
        {
            var claim = await new OutboxStore(context).ClaimScopedAsync(Scope, "unpinned-worker", Lease, Now);
            Assert.True(claim.IsClaimed);
            Assert.Equal(unpinned.DispatchId, claim.Claim!.DispatchId);
        }

        var lease = new DispatchLease
        {
            DispatchId = "broker-1",
            LeaseId = "lease-1",
            FencingToken = 1,
            AttemptId = request.AttemptId,
            RouteVersionId = request.RouteVersionId,
            ExpiresAt = Now + Lease
        };

        var reader = CreatePayloadReader(new ContextFactory(fixture), spyProvider);
        var foreignTenant = Scope.Create(TenantId.Create("globex"), Scope.App, Scope.Stream);
        var foreignApp = Scope.Create(Scope.Tenant, AppId.Create("marketing"), Scope.Stream);
        var foreignStream = Scope.Create(Scope.Tenant, Scope.App, StreamId.Create("alerts"));

        Assert.Null(await reader.ReadAsync(lease, foreignTenant, Now.AddSeconds(1)));
        Assert.Null(await reader.ReadAsync(lease, foreignApp, Now.AddSeconds(1)));
        Assert.Null(await reader.ReadAsync(lease, foreignStream, Now.AddSeconds(1)));
        Assert.Null(await reader.ReadAsync(lease with { RouteVersionId = "other-route" }, Scope, Now.AddSeconds(1)));
        Assert.Null(await reader.ReadAsync(lease with { AttemptId = unpinned.DispatchId.ToString("N") }, Scope, Now.AddSeconds(1)));
        Assert.Null(await reader.ReadAsync(lease with { AttemptId = Guid.NewGuid().ToString("N") }, Scope, Now.AddSeconds(1)));
        Assert.Equal(0, spyProvider.UnprotectCalls);
    }

    [Fact]
    public async Task PinnedDispatchPayloadReaderReturnsNullOnMissingPayloadAndPreservesForeignCiphertextFailure()
    {
        var provider = new EphemeralDataProtectionProvider();
        var rendered = CreateRenderedSnapshot(Scope);
        var missingPayload = await SeedDispatchAsync(Scope, Now.AddMinutes(-2), bindSender: true);
        await SeedRouteAsync();

        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));
        await CreateRelay(queue).RunOnceAsync(Now);
        var missingRequest = Assert.Single(queue.Requests);
        Assert.Equal(missingPayload.DispatchId.ToString("N"), missingRequest.AttemptId);

        var reader = CreatePayloadReader(new ContextFactory(fixture), provider);
        var missingLease = new DispatchLease
        {
            DispatchId = "broker-missing",
            LeaseId = "lease-missing",
            FencingToken = 1,
            AttemptId = missingRequest.AttemptId,
            RouteVersionId = missingRequest.RouteVersionId,
            ExpiresAt = Now + Lease
        };

        Assert.Null(await reader.ReadAsync(missingLease, Scope, Now.AddSeconds(1)));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(missingPayload.DispatchId));

        var foreignCipher = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedProtectedPayloadAsync(Scope, foreignCipher.MessageId, rendered, provider, Scope, Now.AddMinutes(-1),
            protectorMessageId: Guid.NewGuid());
        await CreateRelay(queue).RunOnceAsync(Now);
        var foreignRequest = queue.Requests[1];
        Assert.Equal(foreignCipher.DispatchId.ToString("N"), foreignRequest.AttemptId);

        var foreignLease = new DispatchLease
        {
            DispatchId = "broker-foreign",
            LeaseId = "lease-foreign",
            FencingToken = 1,
            AttemptId = foreignRequest.AttemptId,
            RouteVersionId = foreignRequest.RouteVersionId,
            ExpiresAt = Now + Lease
        };

        await Assert.ThrowsAsync<CryptographicException>(() => reader.ReadAsync(foreignLease, Scope, Now.AddSeconds(1)));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(foreignCipher.DispatchId));
    }

    [Fact]
    public async Task PinnedDispatchPayloadReaderPreservesCancellationAndDoesNotMutateState()
    {
        var provider = new EphemeralDataProtectionProvider();
        var rendered = CreateRenderedSnapshot(Scope);
        var own = await SeedDispatchAsync(Scope, Now.AddMinutes(-1), bindSender: true);
        await SeedProtectedPayloadAsync(Scope, own.MessageId, rendered, provider, Scope, Now.AddMinutes(-1));
        await SeedRouteAsync();

        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.QueueUnavailable));
        await CreateRelay(queue).RunOnceAsync(Now);
        var request = Assert.Single(queue.Requests);

        var lease = new DispatchLease
        {
            DispatchId = "broker-cancel",
            LeaseId = "lease-cancel",
            FencingToken = 1,
            AttemptId = request.AttemptId,
            RouteVersionId = request.RouteVersionId,
            ExpiresAt = Now + Lease
        };

        var reader = CreatePayloadReader(new ContextFactory(fixture), provider);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(lease, Scope, Now.AddSeconds(1), cts.Token));
        Assert.Equal((int)OutboxState.InProgress, await StateAsync(own.DispatchId));
        Assert.Equal(Route, await PinnedAsync(own.DispatchId));
    }

    [Fact]
    public async Task PinnedSnapshotFeedsOneAdmittedFakeHandoffWithStableMime()
    {
        var setup = await SeedSnapshotAsync();
        var time = new DispatchClock(Now);
        var snapshots = MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, time);
        var attemptId = Guid.ParseExact(setup.Lease.AttemptId, "N");

        var first = Assert.IsType<AttemptSnapshot>(await snapshots.LoadAsync(attemptId));
        var second = Assert.IsType<AttemptSnapshot>(await snapshots.LoadAsync(attemptId));
        Assert.Equal(first.RenderedMime, second.RenderedMime);
        Assert.Equal(first.ContentHash, second.ContentHash);
        Assert.Equal(setup.Lease.ExpiresAt, first.ExpiresAt);

        var ports = new RecordingDispatchPorts();
        var worker = CreateWorker(snapshots, ports, time);
        var result = await worker.RunOnceAsync(new DispatchWorkItem(attemptId, "fixture-worker", Lease));

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.Equal(["claim", "admit", "submit", "persist"], ports.Calls);
        var submission = Assert.Single(ports.Submissions);
        Assert.Equal(setup.Lease.AttemptId, submission.AttemptId);
        Assert.Equal(Route.Value, submission.RouteVersionId);
        Assert.Equal(SenderId.ToString("N"), submission.SenderIdentityId);
        Assert.Equal("recipient@fixture.invalid", submission.Recipient.Address);
        Assert.Equal(first.RenderedMime, submission.RenderedMime);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(submission.RenderedMime)).ToLowerInvariant(), submission.ContentHash);
        using var bytes = new MemoryStream(submission.RenderedMime);
        var mime = await MimeKit.MimeMessage.LoadAsync(bytes);
        Assert.Equal("sender@fixture.invalid", Assert.Single(mime.From.Mailboxes).Address);
        Assert.Equal(submission.Recipient.Address, Assert.Single(mime.To.Mailboxes).Address);
        Assert.Equal("Welcome", mime.Subject);
        Assert.Equal($"{submission.MessageId}.{submission.Recipient.RecipientId}@fixture.invalid", mime.MessageId);
        Assert.Equal(Now.AddMinutes(-2), mime.Date);
        Assert.Contains(setup.Rendered.PlainText, mime.TextBody, StringComparison.Ordinal);
        Assert.Contains(setup.Rendered.HtmlText, mime.HtmlBody, StringComparison.Ordinal);
        Assert.DoesNotContain("bounce@fixture.invalid", System.Text.Encoding.UTF8.GetString(submission.RenderedMime));
        Assert.Equal((int)OutboxState.Sent, await StateAsync(attemptId));
        Assert.Single(setup.Queue.Requests);
    }

    [Theory]
    [InlineData("attempt")]
    [InlineData("scope")]
    [InlineData("sender")]
    [InlineData("route")]
    [InlineData("options")]
    [InlineData("template")]
    [InlineData("version")]
    [InlineData("template-hash")]
    [InlineData("absent-pin")]
    [InlineData("absent-render")]
    [InlineData("expired-lease")]
    [InlineData("unverified-sender")]
    [InlineData("invalid-header")]
    [InlineData("marketing")]
    [InlineData("mime-size")]
    [InlineData("retry-window")]
    public async Task PinnedSnapshotRefusesInvalidInputBeforeFakeHandoff(string failure)
    {
        var setup = await SeedSnapshotAsync(
            pin: failure != "absent-pin", protect: failure != "absent-render",
            maxPayloadBytes: failure == "mime-size" ? 32 : 8192);
        if (failure == "unverified-sender")
        {
            await fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET verification_status=0 WHERE id='{SenderId}';");
        }

        var headers = failure switch
        {
            "sender" => setup.Headers with { SenderId = Guid.NewGuid() },
            "route" => setup.Headers with { RouteVersion = RouteVersionId.Create("other-route") },
            "options" => setup.Headers with { RouteOptionsRef = "fixture/other" },
            "template" => setup.Headers with { TemplateId = "other-template" },
            "version" => setup.Headers with { TemplateVersion = 2 },
            "template-hash" => setup.Headers with { TemplateContentHash = new string('0', 64) },
            "invalid-header" => setup.Headers with { Subject = "Welcome\r\nBcc: other@fixture.invalid" },
            "marketing" => setup.Headers with { MailClass = UnsubscribeMailClass.Marketing },
            _ => setup.Headers,
        };
        var scope = failure == "scope" ? Scope.Create(Scope.Tenant, AppId.Create("marketing"), Scope.Stream) : Scope;
        var lease = failure == "expired-lease" ? setup.Lease with { ExpiresAt = Now } : setup.Lease;
        Guid attemptId = failure == "attempt" ? Guid.NewGuid() : Guid.ParseExact(lease.AttemptId, "N");
        var clock = new DispatchClock(Now);
        var snapshots = MakeSnapshotStore(setup, lease, scope, headers, clock,
            failure == "retry-window" ? Now.AddHours(2) : null);
        var ports = new RecordingDispatchPorts();

        var result = await CreateWorker(snapshots, ports, clock)
            .RunOnceAsync(new DispatchWorkItem(attemptId, "fixture-worker", Lease));

        Assert.Equal(DispatchWorkerStatus.SnapshotUnavailable, result.Status);
        Assert.Equal(["claim"], ports.Calls);
        Assert.Empty(ports.Submissions);
    }

    [Fact]
    public async Task PinnedSnapshotPreservesCancellationAndRechecksTheBrokerExpiry()
    {
        var setup = await SeedSnapshotAsync();
        var time = new DispatchClock(Now, Now + Lease);
        var snapshots = MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, time);
        var attemptId = Guid.ParseExact(setup.Lease.AttemptId, "N");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => snapshots.LoadAsync(attemptId, new CancellationToken(canceled: true)));
        Assert.Null(await snapshots.LoadAsync(attemptId));
    }

    [Fact]
    public async Task PinnedSnapshotRechecksRetryExpiryBeforeReturning()
    {
        var setup = await SeedSnapshotAsync();
        DateTimeOffset retryExpiry = Now.AddSeconds(1);
        var time = new DispatchClock(Now, retryExpiry);
        var snapshots = MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, time, retryExpiry);

        Assert.Null(await snapshots.LoadAsync(Guid.ParseExact(setup.Lease.AttemptId, "N")));
    }

    [Theory]
    [InlineData(SubmissionOutcome.AcceptedByTransport, DispatchWorkerStatus.Accepted, DeliveryEventType.AcceptedByTransport)]
    [InlineData(SubmissionOutcome.Unknown, DispatchWorkerStatus.Unknown, DeliveryEventType.Unknown)]
    public async Task WorkerCommitsTerminalHandoffAndFeedbackCanCorrelateAfterRestart(
        SubmissionOutcome outcome, DispatchWorkerStatus expectedStatus, DeliveryEventType eventType)
    {
        var setup = await SeedSnapshotAsync();
        var clock = new DispatchClock(Now);
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        var snapshots = MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, clock);
        var snapshot = Assert.IsType<AttemptSnapshot>(await snapshots.LoadAsync(id));

        await using (var context = fixture.CreateContext())
        {
            var ports = new RecordingDispatchPorts(new AttemptLeaseStore(context), outcome);
            var worker = new DispatchWorker(ports, snapshots, ports, ports,
                HandoffStore(context, snapshot.Route, clock), new RoutePauseService(clock), new RouteHealthService(clock), clock);
            var work = new DispatchWorkItem(id, "fixture-worker", Lease);

            var result = await worker.RunOnceAsync(work);
            Assert.Equal(expectedStatus, result.Status);
            Assert.Equal(CreateTransportResult(outcome).TransportReceiptId, result.NewlyRecordedTransportReceiptId);
            Assert.Equal(DispatchWorkerStatus.NotLeased, (await worker.RunOnceAsync(work)).Status);
            Assert.Single(ports.Submissions);
        }

        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
        Assert.Equal((int)eventType, await fixture.ScalarAsync<int>("SELECT event_type FROM mailer_delivery_events"));
        Assert.Single(setup.Queue.Requests);
        var restartedClock = new DispatchClock(Now.AddSeconds(5));
        await using var restarted = fixture.CreateContext();
        var replay = OutcomeRequest(id, CreateTransportResult(outcome)) with { ObservedAt = Now.AddSeconds(4) };
        var replayStore = HandoffStore(restarted, snapshot.Route, restartedClock);
        var durable = await replayStore.RecordOutcomeAsync(replay);
        Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.AlreadyRecorded, durable.Status);
        Assert.Equal(Now, durable.Evidence!.CompletedAt);
        Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Rejected,
            (await replayStore.RecordOutcomeAsync(outcome == SubmissionOutcome.AcceptedByTransport
                ? replay with { Result = replay.Result with { TransportReceiptId = "different-receipt" } }
                : OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport)))).Status);
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));

        var feedback = new CallbackCorrelationStore(restarted, snapshot.Route, "fixture-handoff", "fixture-feedback", restartedClock);
        Assert.Equal(CallbackWriteStatus.Recorded, await feedback.RecordCallbackAsync(new DeliveryEvent
        {
            EventId = "fixture-notification",
            TenantId = Scope.Tenant.Value,
            MessageId = snapshot.MessageId,
            RecipientId = snapshot.RecipientId,
            AttemptId = id.ToString("D"),
            RouteVersionId = Route.Value,
            Type = DeliveryEventType.Delay,
            ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
            SourceNamespace = "fixture-feedback",
            SourceEventId = "fixture-notification",
            OccurredAt = Now.AddSeconds(1),
            ObservedAt = Now.AddSeconds(1),
            Quarantined = false,
        }));
        Assert.Equal(2L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Theory]
    [InlineData("missing-pin", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData("wrong-owner", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData("stale-fence", Dispatch.AttemptOutcomeWriteStatus.LeaseLost)]
    [InlineData("wrong-instance", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData("wrong-route", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData("before-claim", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    [InlineData("at-expiry", Dispatch.AttemptOutcomeWriteStatus.LeaseLost)]
    [InlineData("invalid-receipt", Dispatch.AttemptOutcomeWriteStatus.Rejected)]
    public async Task UnmatchedHandoffLeavesBothDurableRowsUntouched(string fault, Dispatch.AttemptOutcomeWriteStatus expected)
    {
        var setup = await SeedSnapshotAsync(pin: fault != "missing-pin");
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var context = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(context).FindUsableAsync(Scope, SenderId, Route));
        var leases = new AttemptLeaseStore(context);
        Assert.True((await leases.ClaimAsync(id, "fixture-worker", Lease, Now)).IsClaimed);
        var request = OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport));
        request = fault switch
        {
            "wrong-owner" => request with { LeaseOwner = "different-owner" },
            "stale-fence" => request with { Fence = 2 },
            "wrong-instance" => request with { Result = request.Result with { TransportInstanceId = "different-instance" } },
            "before-claim" => request with { ObservedAt = Now.AddSeconds(-1) },
            "at-expiry" => request with { ObservedAt = Now + Lease },
            "invalid-receipt" => request with { Result = request.Result with { TransportReceiptId = "\uD800" } },
            _ => request,
        };
        if (fault == "wrong-route")
        {
            route = RouteVersion.Create(RouteVersionId.Create("other-route"), route.Scope, route.Identity, route.TransportKey,
                route.InstanceId, route.SecretRef, route.OptionsRef, route.Limits, route.Verification, route.IsEnabled);
        }

        var result = await HandoffStore(context, route, new DispatchClock(Now + Lease)).RecordOutcomeAsync(request);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Evidence);
        Assert.False(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id)).IsTerminal);
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task FailedHandoffInsertRollsBackTheTerminalWrite()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var context = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(context).FindUsableAsync(Scope, SenderId, Route));
        var leases = new AttemptLeaseStore(context);
        Assert.True((await leases.ClaimAsync(id, "fixture-worker", Lease, Now)).IsClaimed);
        await fixture.ExecuteAsync("ALTER TABLE mailer_delivery_events ADD CONSTRAINT fixture_no_handoff CHECK (provenance_class <> 0)");
        try
        {
            var store = HandoffStore(context, route, new DispatchClock(Now));
            var request = OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport));
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.RecordOutcomeAsync(request));
            Assert.False(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id)).IsTerminal);
            Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => store.RecordOutcomeAsync(request, new CancellationToken(canceled: true)));
        }
        finally
        {
            await fixture.ExecuteAsync("ALTER TABLE mailer_delivery_events DROP CONSTRAINT fixture_no_handoff");
        }
    }

    [Fact]
    public async Task ReplayDoesNotInventAnAuthoritativeHandoffForALegacyTerminalAttempt()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var context = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(context).FindUsableAsync(Scope, SenderId, Route));
        var leases = new AttemptLeaseStore(context);
        Assert.True((await leases.ClaimAsync(id, "fixture-worker", Lease, Now)).IsClaimed);
        var terminal = await leases.CompleteAsync(new AttemptCompletionRequest(id, AttemptCompletion.AcceptedByTransport, 1), Now);
        Assert.Equal(AttemptCompletionStatus.Recorded, terminal.Status);

        var request = OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport));
        var result = await HandoffStore(context, route, new DispatchClock(Now)).RecordOutcomeAsync(request);

        Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Rejected, result.Status);
        Assert.True(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id)).IsTerminal);
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task CancellationDuringHandoffRollsBackTheStagedOutcome()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var context = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(context).FindUsableAsync(Scope, SenderId, Route));
        var leases = new AttemptLeaseStore(context);
        Assert.True((await leases.ClaimAsync(id, "fixture-worker", Lease, Now)).IsClaimed);
        using var cancellation = new CancellationTokenSource();
        var clock = new DispatchClock(Now, onSecondRead: cancellation.Cancel);
        var store = HandoffStore(context, route, clock);
        var request = OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.RecordOutcomeAsync(request, cancellation.Token));

        Assert.False(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id)).IsTerminal);
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
    }

    [Fact]
    public async Task GuardedWorkerCommitsSubmitFenceBeforeTransportAndRecordsAcceptedOnce()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        var clock = new DispatchClock(Now);
        var contexts = new ContextFactory(fixture);
        var snapshots = MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, clock);
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        bool sawMarkerInSeparateContext = false;
        var transport = new CallbackTransport(async _ =>
        {
            await using var separate = fixture.CreateContext();
            var lease = await new AttemptLeaseStore(separate).GetLeaseAsync(id);
            sawMarkerInSeparateContext = lease is { IsSubmitFenced: true, IsTerminal: false, Fence: 1, LeaseOwner: "guarded-worker" };
            return CreateTransportResult(SubmissionOutcome.AcceptedByTransport);
        });

        var fence = new PostgresAttemptSubmitFence(contexts, clock);
        var admission = new FixedAdmissionStore(true, "guarded-worker", 1, Now + Lease);
        var worker = fence.CreateGuardedWorker(snapshots, admission, transport, route, "fixture-handoff", "fixture-feedback",
            new RoutePauseService(clock), new RouteHealthService(clock));

        var work = new DispatchWorkItem(id, "guarded-worker", Lease);
        var result = await worker.RunOnceAsync(work);

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.Equal(1, result.TransportCalls);
        Assert.True(sawMarkerInSeparateContext);
        Assert.Equal(CreateTransportResult(SubmissionOutcome.AcceptedByTransport).TransportReceiptId, result.NewlyRecordedTransportReceiptId);
        Assert.Equal(1L, await fixture.ScalarAsync<long>($"SELECT count(*) FROM mailer_delivery_events WHERE event_type = {(int)DeliveryEventType.AcceptedByTransport}"));

        var second = await worker.RunOnceAsync(work);
        Assert.Equal(DispatchWorkerStatus.NotLeased, second.Status);
        Assert.Equal(1, transport.Calls);
    }

    [Fact]
    public async Task SubmitFenceRefusesStaleOwnersWrongFenceAmbientTxAndDeniedOrExpiredAck()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var context = fixture.CreateContext();
        var leases = new AttemptLeaseStore(context);
        var claim = await leases.ClaimAsync(id, "worker-a", Lease, Now);
        Assert.True(claim.IsClaimed);

        Assert.Equal(AttemptSubmitReservationStatus.LeaseLost,
            (await leases.ReserveForSubmitAsync(id, "worker-b", 1, Now.AddSeconds(1))).Status);
        Assert.Equal(AttemptSubmitReservationStatus.LeaseLost,
            (await leases.ReserveForSubmitAsync(id, "worker-a", 2, Now.AddSeconds(1))).Status);
        Assert.Equal(AttemptSubmitReservationStatus.LeaseLost,
            (await leases.ReserveForSubmitAsync(id, "worker-a", 1, Now + Lease)).Status);

        using (var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.Equal(AttemptSubmitReservationStatus.Rejected,
                (await leases.ReserveForSubmitAsync(id, "worker-a", 1, Now.AddSeconds(1))).Status);
            scope.Complete();
        }

        await using (var efTx = await context.Database.BeginTransactionAsync())
        {
            Assert.Equal(AttemptSubmitReservationStatus.Rejected,
                (await leases.ReserveForSubmitAsync(id, "worker-a", 1, Now.AddSeconds(1))).Status);
            await efTx.RollbackAsync();
        }

        var reserved = await leases.ReserveForSubmitAsync(id, "worker-a", 1, Now.AddSeconds(1));
        Assert.True(reserved.IsReserved);
        Assert.Equal(AttemptSubmitReservationStatus.AlreadyReserved,
            (await leases.ReserveForSubmitAsync(id, "worker-a", 1, Now.AddSeconds(2))).Status);

        // Denied admission or lease expiry during reservation acknowledgement must not start transport.
        var setup2 = await SeedSnapshotAsync(seedRoute: false);
        Guid id2 = Guid.ParseExact(setup2.Lease.AttemptId, "N");
        var contexts = new ContextFactory(fixture);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var deniedClock = new DispatchClock(Now);
        var deniedWorker = new DispatchWorker(
            new PostgresAttemptSubmitFence(contexts, deniedClock).CreateLeaseStore(),
            MakeSnapshotStore(setup2, setup2.Lease, Scope, setup2.Headers, deniedClock),
            new FixedAdmissionStore(false, "worker-c", 1, Now + Lease),
            transport,
            new RecordingDispatchPorts(),
            new RoutePauseService(deniedClock),
            new RouteHealthService(deniedClock),
            deniedClock,
            new PostgresAttemptSubmitFence(contexts, deniedClock));

        var deniedResult = await deniedWorker.RunOnceAsync(new DispatchWorkItem(id2, "worker-c", Lease));
        Assert.Equal(DispatchWorkerStatus.Denied, deniedResult.Status);
        Assert.Equal(0, transport.Calls);
        Assert.False(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id2)).IsSubmitFenced);

        // Lease expiry right after reservation commits prevents transport.
        DateTimeOffset expiringNow = Now;
        var expiringClock = new DelegateClock(() => expiringNow);
        var setup3 = await SeedSnapshotAsync(seedRoute: false);
        Guid id3 = Guid.ParseExact(setup3.Lease.AttemptId, "N");
        var realFence = new PostgresAttemptSubmitFence(contexts, expiringClock);
        var advancingFence = new PostReserveActionFence(realFence, () => expiringNow = Now + Lease);
        var expiringWorker = new DispatchWorker(
            realFence.CreateLeaseStore(),
            MakeSnapshotStore(setup3, setup3.Lease, Scope, setup3.Headers, new DispatchClock(Now)),
            new FixedAdmissionStore(true, "worker-d", 1, Now + Lease),
            transport,
            new RecordingDispatchPorts(),
            new RoutePauseService(expiringClock),
            new RouteHealthService(expiringClock),
            expiringClock,
            advancingFence);

        var expiredAckResult = await expiringWorker.RunOnceAsync(new DispatchWorkItem(id3, "worker-d", Lease));
        Assert.Equal(DispatchWorkerStatus.Denied, expiredAckResult.Status);
        Assert.Equal(0, transport.Calls);
        Assert.True(Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id3)).IsSubmitFenced);
    }

    [Fact]
    public async Task ScopedOutboundDispatchExecutesOneAdmittedPassAndSettlesTransactionally()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        var clock = new DispatchClock(Now);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch = new ScopedOutboundDispatch(
            setup.Contexts,
            setup.DataProtection,
            Scope,
            route,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        var result = await dispatch.RunOnceAsync(
            setup.Lease,
            setup.Headers,
            "outbound-worker-1",
            Lease,
            attemptNumber: 1,
            retryExpiresAt: Now.AddMinutes(30));

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.Equal(1, result.TransportCalls);
        Assert.Equal("fixture-receipt", result.NewlyRecordedTransportReceiptId);
        Assert.Equal(1, transport.Calls);
        Assert.Equal((int)OutboxState.Sent, await StateAsync(id));
        Assert.Equal(1L, await fixture.ScalarAsync<long>($"SELECT count(*) FROM mailer_delivery_events WHERE event_type = {(int)DeliveryEventType.AcceptedByTransport}"));
        Assert.Single(setup.Queue.Requests);

        await using var checkCtx = fixture.CreateContext();
        var finalLease = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(checkCtx).GetLeaseAsync(id));
        Assert.True(finalLease.IsTerminal);
        Assert.True(finalLease.IsSubmitFenced);

        var second = await dispatch.RunOnceAsync(
            setup.Lease,
            setup.Headers,
            "outbound-worker-2",
            Lease,
            attemptNumber: 1,
            retryExpiresAt: Now.AddMinutes(30));

        Assert.Equal(DispatchWorkerStatus.NotLeased, second.Status);
        Assert.Equal(0, second.TransportCalls);
        Assert.Equal(1, transport.Calls);
    }

    [Theory]
    [InlineData("global", null, null, null, true)]
    [InlineData("stream", "acme", "billing", "transactional", true)]
    [InlineData("stream", "acme", "marketing", "transactional", false)]
    [InlineData("stream", "acme", "billing", "alerts", false)]
    [InlineData("stream", "globex", "billing", "transactional", false)]
    public async Task ScopedOutboundDispatchEnforcesExactAndGlobalSuppressionBoundaries(
        string scopeKind, string? tenant, string? app, string? stream, bool shouldBlock)
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        await SeedSuppressionAsync(scopeKind, tenant, app, stream, "recipient@fixture.invalid");

        var clock = new DispatchClock(Now);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch = new ScopedOutboundDispatch(
            setup.Contexts,
            setup.DataProtection,
            Scope,
            route,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        var result = await dispatch.RunOnceAsync(
            setup.Lease,
            setup.Headers,
            "outbound-worker",
            Lease,
            attemptNumber: 1,
            retryExpiresAt: Now.AddMinutes(30));

        if (shouldBlock)
        {
            Assert.Equal(DispatchWorkerStatus.Denied, result.Status);
            Assert.Equal(0, result.TransportCalls);
            Assert.Equal(0, transport.Calls);
            await using var checkCtx = fixture.CreateContext();
            var leaseRow = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(checkCtx).GetLeaseAsync(id));
            Assert.False(leaseRow.IsSubmitFenced);
            Assert.False(leaseRow.IsTerminal);
        }
        else
        {
            Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
            Assert.Equal(1, result.TransportCalls);
            Assert.Equal(1, transport.Calls);
        }
    }

    [Fact]
    public async Task ScopedOutboundDispatchRejectsMalformedExpiredWrongAttemptAndMismatchedRoute()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        var clock = new DispatchClock(Now);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch = new ScopedOutboundDispatch(
            setup.Contexts,
            setup.DataProtection,
            Scope,
            route,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        DispatchLease[] malformed =
        [
            setup.Lease with { DispatchId = " " },
            setup.Lease with { LeaseId = "" },
            setup.Lease with { FencingToken = 0 },
            setup.Lease with { AttemptId = id.ToString("D") },
            setup.Lease with { AttemptId = Guid.Empty.ToString("N") },
            setup.Lease with { ExpiresAt = default },
            setup.Lease with { RouteVersionId = "other-route" }
        ];

        foreach (var badLease in malformed)
        {
            var r = await dispatch.RunOnceAsync(badLease, setup.Headers, "outbound-worker", Lease, 1, Now.AddMinutes(30));
            Assert.Equal(DispatchWorkerStatus.Rejected, r.Status);
            Assert.Equal(0, r.TransportCalls);
        }

        var expiredResult = await dispatch.RunOnceAsync(
            setup.Lease with { ExpiresAt = Now },
            setup.Headers,
            "outbound-worker",
            Lease,
            1,
            Now.AddMinutes(30));
        Assert.Equal(DispatchWorkerStatus.NotLeased, expiredResult.Status);
        Assert.Equal(0, expiredResult.TransportCalls);

        var wrongAttemptResult = await dispatch.RunOnceAsync(
            setup.Lease with { AttemptId = Guid.NewGuid().ToString("N") },
            setup.Headers,
            "outbound-worker",
            Lease,
            1,
            Now.AddMinutes(30));
        Assert.Equal(DispatchWorkerStatus.SnapshotUnavailable, wrongAttemptResult.Status);
        Assert.Equal(0, wrongAttemptResult.TransportCalls);

        var wrongHeaderOptions = await dispatch.RunOnceAsync(
            setup.Lease,
            setup.Headers with { RouteOptionsRef = "fixture/other-options" },
            "outbound-worker",
            Lease,
            1,
            Now.AddMinutes(30));
        Assert.Equal(DispatchWorkerStatus.Rejected, wrongHeaderOptions.Status);
        Assert.Equal(0, wrongHeaderOptions.TransportCalls);

        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var mismatchedInstanceRoute = RouteVersion.Create(
            Route, Scope, sender, "fake", "other-instance", "fixture/ref", "fixture/options",
            RouteLimits.Create(1, 8192), RouteVerificationState.Verified, true);
        var mismatchedInstanceDispatch = new ScopedOutboundDispatch(
            setup.Contexts,
            setup.DataProtection,
            Scope,
            mismatchedInstanceRoute,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        var instanceMismatchResult = await mismatchedInstanceDispatch.RunOnceAsync(
            setup.Lease,
            setup.Headers,
            "outbound-worker",
            Lease,
            1,
            Now.AddMinutes(30));
        Assert.Equal(DispatchWorkerStatus.SnapshotUnavailable, instanceMismatchResult.Status);
        Assert.Equal(0, instanceMismatchResult.TransportCalls);

        var setupOptions = await SeedSnapshotAsync(seedRoute: false);
        var mismatchedOptionsRoute = RouteVersion.Create(
            Route, Scope, sender, "fake", "loopback", "fixture/ref", "fixture/other-options",
            RouteLimits.Create(1, 8192), RouteVerificationState.Verified, true);
        var mismatchedOptionsDispatch = new ScopedOutboundDispatch(
            setupOptions.Contexts,
            setupOptions.DataProtection,
            Scope,
            mismatchedOptionsRoute,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        var optionsMismatchResult = await mismatchedOptionsDispatch.RunOnceAsync(
            setupOptions.Lease,
            setupOptions.Headers with { RouteOptionsRef = "fixture/other-options" },
            "outbound-worker",
            Lease,
            1,
            Now.AddMinutes(30));
        Assert.Equal(DispatchWorkerStatus.SnapshotUnavailable, optionsMismatchResult.Status);
        Assert.Equal(0, optionsMismatchResult.TransportCalls);
        Assert.Equal(0, transport.Calls);
    }

    [Fact]
    public async Task ScopedOutboundDispatchBoundsPostgresClaimToBrokerDeadlineAcrossElapsedTime()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        DateTimeOffset currentNow = Now;
        var clock = new DelegateClock(() => currentNow);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch = new ScopedOutboundDispatch(
            setup.Contexts,
            setup.DataProtection,
            Scope,
            route,
            transport,
            new RoutePauseService(clock),
            new RouteHealthService(clock),
            "fixture-handoff",
            "fixture-feedback",
            clock);

        DateTimeOffset brokerDeadline = Now.AddSeconds(10);
        currentNow = Now.AddSeconds(4);

        var result = await dispatch.RunOnceAsync(
            setup.Lease with { ExpiresAt = brokerDeadline },
            setup.Headers,
            "bounded-worker",
            TimeSpan.FromSeconds(30),
            1,
            Now.AddMinutes(30));

        Assert.Equal(DispatchWorkerStatus.Accepted, result.Status);
        Assert.Equal(1, result.TransportCalls);
        await using var checkCtx = fixture.CreateContext();
        var leaseRow = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(checkCtx).GetLeaseAsync(id));
        Assert.Equal(brokerDeadline, leaseRow.LeaseExpiresAt);
    }

    [Fact]
    public async Task ScopedOutboundDispatchHonorsRetryExpiryBeforeAndDuringReservationWithoutSending()
    {
        // Case 1: retry cutoff expires before ReserveForSubmitAsync while lease remains open.
        var setup1 = await SeedSnapshotAsync();
        Guid id1 = Guid.ParseExact(setup1.Lease.AttemptId, "N");
        await using var routeCtx1 = fixture.CreateContext();
        var route1 = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx1).FindUsableAsync(Scope, SenderId, Route));

        DateTimeOffset retryCutoff1 = Now.AddSeconds(5);
        int reads1 = 0;
        var clock1 = new DelegateClock(() =>
        {
            int r = reads1++;
            return r >= 4 ? retryCutoff1 : Now;
        });
        var transport1 = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch1 = new ScopedOutboundDispatch(
            setup1.Contexts, setup1.DataProtection, Scope, route1, transport1,
            new RoutePauseService(new DispatchClock(Now)), new RouteHealthService(new DispatchClock(Now)),
            "fixture-handoff", "fixture-feedback", clock1);

        var result1 = await dispatch1.RunOnceAsync(
            setup1.Lease, setup1.Headers, "worker-before", Lease, 1, retryCutoff1);

        Assert.Equal(DispatchWorkerStatus.Denied, result1.Status);
        Assert.Equal(0, result1.TransportCalls);
        Assert.Equal(0, transport1.Calls);
        await using (var check1 = fixture.CreateContext())
        {
            var lease1 = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(check1).GetLeaseAsync(id1));
            Assert.False(lease1.IsSubmitFenced);
            Assert.False(lease1.IsTerminal);
        }

        // Case 2: retry cutoff expires during ReserveForSubmitAsync acknowledgement while lease remains open;
        // durable submit marker is preserved and transport is never invoked.
        var setup2 = await SeedSnapshotAsync(seedRoute: false);
        Guid id2 = Guid.ParseExact(setup2.Lease.AttemptId, "N");
        DateTimeOffset retryCutoff2 = Now.AddSeconds(5);
        int reads2 = 0;
        var clock2 = new DelegateClock(() =>
        {
            int r = reads2++;
            return r >= 5 ? retryCutoff2 : Now;
        });
        var transport2 = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch2 = new ScopedOutboundDispatch(
            setup2.Contexts, setup2.DataProtection, Scope, route1, transport2,
            new RoutePauseService(new DispatchClock(Now)), new RouteHealthService(new DispatchClock(Now)),
            "fixture-handoff", "fixture-feedback", clock2);

        var result2 = await dispatch2.RunOnceAsync(
            setup2.Lease, setup2.Headers, "worker-during", Lease, 1, retryCutoff2);

        Assert.Equal(DispatchWorkerStatus.Denied, result2.Status);
        Assert.Equal(0, result2.TransportCalls);
        Assert.Equal(0, transport2.Calls);
        Assert.Single(setup2.Queue.Requests);
        await using (var check2 = fixture.CreateContext())
        {
            var lease2 = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(check2).GetLeaseAsync(id2));
            Assert.True(lease2.IsSubmitFenced);
            Assert.False(lease2.IsTerminal);
        }
    }

    [Fact]
    public async Task ScopedOutboundDispatchPreservesCancellationAndFailsClosedOnPersistenceFailure()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        var clock = new DispatchClock(Now);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var dispatch = new ScopedOutboundDispatch(
            setup.Contexts, setup.DataProtection, Scope, route, transport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", clock);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            dispatch.RunOnceAsync(setup.Lease, setup.Headers, "cancel-worker", Lease, 1, Now.AddMinutes(30), cts.Token));
        Assert.Equal(0, transport.Calls);

        // Fail closed when admission persistence read fails (5th DbContext creation).
        int ctxCalls = 0;
        var failingOnAdmission = new FailingNthContextFactory(setup.Contexts, () => ++ctxCalls == 5);
        var failingDispatch = new ScopedOutboundDispatch(
            failingOnAdmission, setup.DataProtection, Scope, route, transport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", clock);

        var failedResult = await failingDispatch.RunOnceAsync(
            setup.Lease, setup.Headers, "fail-closed-worker", Lease, 1, Now.AddMinutes(30));

        Assert.Equal(DispatchWorkerStatus.Denied, failedResult.Status);
        Assert.Equal(0, failedResult.TransportCalls);
        Assert.Equal(0, transport.Calls);
        await using var checkCtx = fixture.CreateContext();
        var leaseRow = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(checkCtx).GetLeaseAsync(id));
        Assert.False(leaseRow.IsSubmitFenced);
    }

    private async Task SeedSuppressionAsync(string scopeKind, string? tenant, string? app, string? stream, string recipient)
    {
        await using var context = fixture.CreateContext();
        var connection = (Npgsql.NpgsqlConnection)context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var cmd = new Npgsql.NpgsqlCommand(
            """
            INSERT INTO mailer_suppressions (
                id, scope_kind, tenant_id, app_id, stream_id, recipient, reason,
                source_namespace, source_event_id, created_at)
            VALUES (
                @id, @scope_kind, @tenant_id, @app_id, @stream_id, @recipient, 'complaint',
                'fixture.feedback', @source_event_id, @created_at);
            """,
            connection);
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@scope_kind", scopeKind);
        cmd.Parameters.AddWithValue("@tenant_id", (object?)tenant ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@app_id", (object?)app ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@stream_id", (object?)stream ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@recipient", recipient);
        cmd.Parameters.AddWithValue("@source_event_id", $"supp-{Guid.NewGuid():N}");
        cmd.Parameters.AddWithValue("@created_at", Now);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task SettlementFailurePreservesMarkerAndRecoveryRecordsUnknownWithoutSecondSend()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        var contexts = new ContextFactory(fixture);
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        var sendClock = new DispatchClock(Now);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var worker = new PostgresAttemptSubmitFence(contexts, sendClock).CreateGuardedWorker(
            MakeSnapshotStore(setup, setup.Lease, Scope, setup.Headers, sendClock),
            new FixedAdmissionStore(true, "worker-1", 1, Now + Lease),
            transport,
            route,
            "fixture-handoff",
            "fixture-feedback",
            new RoutePauseService(sendClock),
            new RouteHealthService(sendClock));

        await fixture.ExecuteAsync("ALTER TABLE mailer_delivery_events ADD CONSTRAINT fixture_no_handoff CHECK (provenance_class <> 0)");
        try
        {
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                worker.RunOnceAsync(new DispatchWorkItem(id, "worker-1", Lease)));
        }
        finally
        {
            await fixture.ExecuteAsync("ALTER TABLE mailer_delivery_events DROP CONSTRAINT fixture_no_handoff");
        }

        Assert.Equal(1, transport.Calls);
        await using var checkCtx = fixture.CreateContext();
        var leases = new AttemptLeaseStore(checkCtx);
        var afterFailure = Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id));
        Assert.True(afterFailure.IsSubmitFenced);
        Assert.False(afterFailure.IsTerminal);

        // Ordinary takeover refuses an expired marked row.
        DateTimeOffset afterExpiry = Now + Lease + TimeSpan.FromSeconds(1);
        Assert.Equal(AttemptLeaseStatus.NotAvailable,
            (await leases.ClaimAsync(id, "worker-2", Lease, afterExpiry)).Status);

        // Interrupted recovery can be retried with a fresh recovery claim, never with a send claim.
        var interruptedRecovery = await leases.ClaimForRecoveryAsync(id, "mailer-recovery-1", TimeSpan.FromSeconds(10), afterExpiry);
        Assert.True(interruptedRecovery.IsClaimed);
        Assert.Equal(2, interruptedRecovery.Lease!.Fence);
        Assert.True(interruptedRecovery.Lease.IsSubmitFenced);

        DateTimeOffset retryRecoveryAt = afterExpiry.AddSeconds(11);
        Assert.Equal(AttemptLeaseStatus.NotAvailable,
            (await leases.ClaimAsync(id, "worker-3", Lease, retryRecoveryAt)).Status);

        // Recover even when render payload is unreadable/deleted, before snapshot load or send eligibility.
        await fixture.ExecuteAsync("DELETE FROM mailer_rendered_payloads;");

        var recoveryFence = new PostgresAttemptSubmitFence(contexts, new DispatchClock(retryRecoveryAt));
        var recovered = await recoveryFence.RecoverExpiredMarkedAttemptAsync(
            id, "mailer-recovery-2", Lease, route, "fixture-handoff", "fixture-feedback");

        Assert.True(recovered.Recovered);
        Assert.Equal(3, recovered.Fence);
        Assert.Equal("mailer-recovery-2", recovered.LeaseOwner);
        Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Recorded, recovered.WriteStatus);
        Assert.Equal(1, transport.Calls);

        var finalLease = Assert.IsType<AttemptLease>(await leases.GetLeaseAsync(id));
        Assert.True(finalLease.IsTerminal);
        Assert.True(finalLease.IsSubmitFenced);
        Assert.Equal(3, finalLease.Fence);
        Assert.Equal("mailer-recovery-2", finalLease.LeaseOwner);
        Assert.Equal(1L, await fixture.ScalarAsync<long>($"SELECT count(*) FROM mailer_delivery_events WHERE event_type = {(int)DeliveryEventType.Unknown}"));
    }

    [Theory]
    [InlineData("Bounce")]
    [InlineData("Complaint")]
    public async Task OpaqueSesFeedbackRequiresTheActualCommittedScopedReceipt(string eventType)
    {
        var setup = await SeedSnapshotAsync(transportKey: "ses-v2");
        DispatchEnqueueRequest envelope = Assert.Single(setup.Queue.Requests);
        Guid attemptId = Guid.Parse(envelope.AttemptId);
        var clock = new DispatchClock(Now);
        await using var context = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(context).FindUsableAsync(Scope, SenderId, Route));
        const string configurationSet = "fixture-transactional";
        const string topic = "arn:aws:sns:ap-south-1:123456789012:fixture";
        const string address = "recipient@fixture.invalid";
        const string providerReceipt = "fixture-provider-receipt";
        string routeOptions = $"{TransportRegistration.KeySesRouteOptionsPrefix}{route.OptionsRef}:";
        AdapterFactoryRequest approved = TransportRegistration.Resolve(new Dictionary<string, string?>
        {
            [TransportRegistration.KeyRuntimeMode] = "Remote",
            [TransportRegistration.KeyNonlocalApproved] = "true",
            [TransportRegistration.KeyTransportInstanceId] = route.InstanceId,
            [TransportRegistration.KeySesRegion] = "ap-south-1",
            [TransportRegistration.KeySesWorkloadIdentity] = "fixture-role",
            [routeOptions + "FromEmailAddress"] = "sender@fixture.invalid",
            [routeOptions + "ConfigurationSetName"] = configurationSet,
            [routeOptions + "TenantName"] = "fixture-ses-tenant"
        }, route);
        var config = new SesScopedConfig(approved.FromEmailAddress!, approved.ConfigurationSetName!,
            approved.ProviderTenantName!, Assert.IsType<RouteVersion>(approved.VerifiedRoute));
        var mapped = SesRequestMapper.Map(new TransportSubmission
        {
            TenantId = Scope.Tenant.Value,
            RouteVersionId = route.Id.Value,
            AttemptId = envelope.AttemptId,
            MessageId = envelope.MessageId,
            SenderIdentityId = SenderId.ToString("N"),
            Recipient = new TransportRecipient { RecipientId = envelope.RecipientId, Address = address },
            ContentRef = "fixture-content",
            ContentHash = envelope.ContentHash,
            RenderedMime = "Subject: fixture\r\n\r\nLocal body"u8.ToArray(),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
        }, config);
        Assert.Equal("fixture-ses-tenant", mapped.TenantName);
        Assert.Equal(SesRequestMapper.AttemptTagKey, Assert.Single(mapped.EmailTags).Name);
        string destination = Assert.Single(mapped.Destination.ToAddresses);

        var settings = new Dictionary<string, string?>
        {
            ["Mailer:Feedback:RuntimeMode"] = "Remote",
            ["Mailer:Feedback:Region"] = "ap-south-1",
            ["Mailer:Feedback:QueueUrl"] = "https://sqs.ap-south-1.amazonaws.com/123456789012/fixture",
            ["Mailer:Feedback:TopicArn"] = topic,
            ["Mailer:Feedback:ConfigurationSet"] = configurationSet,
            ["Mailer:Feedback:TenantId"] = Scope.Tenant.Value,
            ["Mailer:Feedback:AppId"] = Scope.App.Value,
            ["Mailer:Feedback:StreamId"] = Scope.Stream.Value,
            ["Mailer:Feedback:RouteVersionId"] = route.Id.Value,
            ["Mailer:Feedback:HandoffNamespace"] = "fixture-handoff",
            ["Mailer:Feedback:CallbackNamespace"] = "fixture-feedback",
            ["Mailer:Feedback:ConnectionString"] =
                new Npgsql.NpgsqlConnectionStringBuilder(fixture.ConnectionString) { SslMode = Npgsql.SslMode.VerifyFull }.ConnectionString,
        };
        var queue = new ReceiptRecordingQueue();
        // Exercise the remote correlation policy with an injected loopback database and in-memory queue.
        SesFeedbackWorker Worker(SesFeedbackWorkerOptions options) => new(options, queue, () =>
            new PostgresSesFeedbackPersistence(fixture.CreateContext(), options.CreateRouteVersion(),
                options.HandoffNamespace, options.CallbackNamespace, clock), clock);
        var worker = Worker(SesFeedbackWorkerOptions.Parse(settings));

        SesFeedbackQueueMessage Feedback(string receipt = providerReceipt, string recipient = address,
            string id = "feedback-event", bool injectScope = false, string? eventOverride = null,
            bool legacyTagsOnly = false, string? otherAttempt = null)
        {
            string type = eventOverride ?? eventType;
            var tags = mapped.EmailTags.ToDictionary(tag => tag.Name, tag => new[] { tag.Value }, StringComparer.Ordinal);
            tags[SesSnsNotificationReader.ConfigurationSetTagKey] = [mapped.ConfigurationSetName];
            if (injectScope)
            {
                tags[SesEventNormalizer.TenantTagKey] = ["other-tenant"];
            }
            if (otherAttempt is not null)
            {
                tags[SesRequestMapper.AttemptTagKey] = [otherAttempt];
            }
            if (legacyTagsOnly)
            {
                tags.Remove(SesRequestMapper.AttemptTagKey);
                tags[SesEventNormalizer.TenantTagKey] = [Scope.Tenant.Value];
                tags[SesEventNormalizer.MessageTagKey] = [envelope.MessageId];
                tags[SesEventNormalizer.RecipientTagKey] = [envelope.RecipientId];
                tags[SesEventNormalizer.AttemptTagKey] = [envelope.AttemptId];
                tags[SesEventNormalizer.RouteVersionTagKey] = [route.Id.Value];
            }

            var payload = new Dictionary<string, object?>
            {
                ["eventType"] = type,
                ["mail"] = new { messageId = receipt, timestamp = Now, destination = new[] { recipient }, tags },
            };
            payload[type.ToLowerInvariant()] = type switch
            {
                "Bounce" => new { timestamp = Now, bounceType = "Permanent", bounceSubType = "General", bouncedRecipients = new[] { new { emailAddress = recipient } } },
                "Complaint" => new { timestamp = Now, complaintFeedbackType = "abuse", complainedRecipients = new[] { new { emailAddress = recipient } } },
                _ => new object(),
            };
            return new(id, id, JsonSerializer.Serialize(new
            {
                Type = "Notification", MessageId = id, TopicArn = topic, Timestamp = Now, Message = JsonSerializer.Serialize(payload),
            }), 1);
        }

        var incoming = Feedback(recipient: destination);
        Assert.True((await new AttemptLeaseStore(context).ClaimAsync(attemptId, "fixture-worker", Lease, Now)).IsClaimed);
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged, await worker.ProcessMessageAsync(incoming, default));
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events"));
        Assert.Empty(queue.Acknowledged);

        var result = CreateTransportResult(SubmissionOutcome.AcceptedByTransport) with { TransportReceiptId = providerReceipt };
        Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Recorded,
            (await HandoffStore(context, route, clock).RecordOutcomeAsync(OutcomeRequest(attemptId, result))).Status);

        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged,
            await worker.ProcessMessageAsync(Feedback(receipt: "forged-receipt"), default));
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged,
            await worker.ProcessMessageAsync(Feedback(recipient: "other@fixture.invalid"), default));
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged,
            await worker.ProcessMessageAsync(Feedback(otherAttempt: Guid.NewGuid().ToString("D")), default));
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged,
            await worker.ProcessMessageAsync(Feedback(injectScope: true), default));
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged,
            await worker.ProcessMessageAsync(Feedback(receipt: "forged-receipt", legacyTagsOnly: true), default));
        foreach (string field in new[] { "TenantId", "AppId", "StreamId", "RouteVersionId" })
        {
            var wrongScope = new Dictionary<string, string?>(settings) { [$"Mailer:Feedback:{field}"] = "different" };
            Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged,
                await Worker(SesFeedbackWorkerOptions.Parse(wrongScope)).ProcessMessageAsync(incoming, default));
        }
        Assert.Empty(queue.Acknowledged);
        Assert.Equal(0L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions"));

        Assert.Equal(SesFeedbackMessageOutcome.RecordedAcknowledged, await worker.ProcessMessageAsync(incoming, default));
        Assert.Equal(SesFeedbackMessageOutcome.DuplicateAcknowledged, await worker.ProcessMessageAsync(incoming, default));
        Assert.Equal(SesFeedbackMessageOutcome.SendIgnoredAcknowledged,
            await worker.ProcessMessageAsync(Feedback(id: "send-event", eventOverride: "Send"), default));
        Assert.Equal(new[] { "feedback-event", "feedback-event", "send-event" }, queue.Acknowledged);
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events WHERE source_namespace = 'fixture-feedback'"));
        Assert.Equal(1L, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_suppressions"));
    }

    private sealed class ReceiptRecordingQueue : ISesFeedbackQueue
    {
        public List<string> Acknowledged { get; } = [];

        public Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SesFeedbackQueueMessage>>([]);

        public Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            Acknowledged.Add(receiptHandle);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AttemptHandoffProofRequiresConsistentCommittedRowsAndIgnoresLaterRemoteFeedback()
    {
        var setup = await SeedSnapshotAsync();
        Guid id = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        var currentNow = Now;
        var clock = new DelegateClock(() => currentNow);

        // Before terminal commit, proof is Unsettled.
        await using (var preCtx = fixture.CreateContext())
        {
            var preProof = await HandoffStore(preCtx, route, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Unsettled, preProof.Status);
            Assert.False(preProof.IsProven);
        }

        // Ambient TransactionScope and pre-existing EF transaction are rejected.
        using (var txScope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            await using var ambientCtx = fixture.CreateContext();
            var ambientProof = await HandoffStore(ambientCtx, route, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Rejected, ambientProof.Status);
            txScope.Complete();
        }

        await using (var efCtx = fixture.CreateContext())
        await using (var efTx = await efCtx.Database.BeginTransactionAsync())
        {
            var efProof = await HandoffStore(efCtx, route, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Rejected, efProof.Status);
            await efTx.RollbackAsync();
        }

        // Claim and write terminal AcceptedByTransport.
        await using (var claimCtx = fixture.CreateContext())
        {
            var claim = await new AttemptLeaseStore(claimCtx).ClaimAsync(id, "fixture-worker", Lease, currentNow);
            Assert.True(claim.IsClaimed);
        }

        await using (var writeCtx = fixture.CreateContext())
        {
            var write = await HandoffStore(writeCtx, route, clock)
                .RecordOutcomeAsync(OutcomeRequest(id, CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
            Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Recorded, write.Status);
        }

        // Advance clock and record legitimate later remote feedback; proof must still match and ignore remote feedback.
        currentNow = Now.AddMinutes(5);
        await using (var feedbackCtx = fixture.CreateContext())
        {
            var feedback = await new CallbackCorrelationStore(feedbackCtx, route, "fixture-handoff", "fixture-feedback", clock)
                .RecordCallbackAsync(new DeliveryEvent
                {
                    EventId = "remote-1",
                    TenantId = Scope.Tenant.Value,
                    MessageId = (await fixture.ScalarAsync<Guid>($"SELECT message_id FROM mailer_outbox WHERE id = '{id}'")).ToString("D"),
                    RecipientId = (await fixture.ScalarAsync<Guid>($"SELECT recipient_id FROM mailer_outbox WHERE id = '{id}'")).ToString("D"),
                    AttemptId = id.ToString("D"),
                    RouteVersionId = Route.Value,
                    Type = DeliveryEventType.RemoteAccepted,
                    ProvenanceClass = DeliveryProvenanceClass.TransportRemote,
                    SourceNamespace = "fixture-feedback",
                    SourceEventId = "remote-evt-1",
                    OccurredAt = currentNow,
                    ObservedAt = currentNow,
                    Quarantined = false
                });
            Assert.Equal(CallbackWriteStatus.Recorded, feedback);
        }

        // Fresh context proves committed handoff without exposing recipient address or raw receipt.
        await using (var proofCtx = fixture.CreateContext())
        {
            var proof = await HandoffStore(proofCtx, route, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Proven, proof.Status);
            Assert.True(proof.IsProven);
            Assert.Equal(SubmissionOutcome.AcceptedByTransport, proof.Outcome);
            Assert.Equal(1L, proof.Fence);
            Assert.Equal("fixture-worker", proof.LeaseOwner);
            Assert.Equal(Now, proof.CompletedAt);
        }

        // Wrong route instance or wrong scope must not prove.
        var wrongInstanceRoute = RouteVersion.Create(
            Route, Scope, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim"),
            "fake", "other-instance", "fixture/ref", "fixture/options", RouteLimits.Create(1, 8192), RouteVerificationState.Verified, true);
        await using (var wrongCtx = fixture.CreateContext())
        {
            var wrongProof = await HandoffStore(wrongCtx, wrongInstanceRoute, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Unsettled, wrongProof.Status);
        }

        var otherScope = Scope.Create(TenantId.Create("globex"), Scope.App, Scope.Stream);
        var wrongScopeRoute = RouteVersion.Create(
            Route, otherScope, SenderIdentity.Create(otherScope, SenderVerificationStatus.Verified, "dkim"),
            "fake", "loopback", "fixture/ref", "fixture/options", RouteLimits.Create(1, 8192), RouteVerificationState.Verified, true);
        await using (var wrongScopeCtx = fixture.CreateContext())
        {
            var wrongScopeProof = await HandoffStore(wrongScopeCtx, wrongScopeRoute, clock).ProveCommittedHandoffAsync(id);
            Assert.Equal(AttemptHandoffProofStatus.Unsettled, wrongScopeProof.Status);
        }
    }

    [Fact]
    public async Task AttemptHandoffProofRejectsLegacyTerminalRowsAndConflictingServerObservations()
    {
        // 1. Legacy terminal row without authoritative delivery event is rejected as Contradictory.
        var legacySetup = await SeedSnapshotAsync();
        Guid legacyId = Guid.ParseExact(legacySetup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));
        var clock = new DispatchClock(Now);

        await using (var leaseCtx = fixture.CreateContext())
        {
            var leases = new AttemptLeaseStore(leaseCtx);
            Assert.True((await leases.ClaimAsync(legacyId, "legacy-worker", Lease, Now)).IsClaimed);
            var completed = await leases.CompleteAsync(
                new AttemptCompletionRequest(legacyId, AttemptCompletion.AcceptedByTransport, 1), Now);
            Assert.Equal(AttemptCompletionStatus.Recorded, completed.Status);
        }

        await using (var proofCtx = fixture.CreateContext())
        {
            var legacyProof = await HandoffStore(proofCtx, route, clock).ProveCommittedHandoffAsync(legacyId);
            Assert.Equal(AttemptHandoffProofStatus.Contradictory, legacyProof.Status);
            Assert.False(legacyProof.IsProven);
        }

        // 2. Conflicting server observation from a second namespace is rejected as Contradictory.
        var conflictSetup = await SeedSnapshotAsync(seedRoute: false);
        Guid conflictId = Guid.ParseExact(conflictSetup.Lease.AttemptId, "N");
        await using (var leaseCtx = fixture.CreateContext())
        {
            Assert.True((await new AttemptLeaseStore(leaseCtx).ClaimAsync(conflictId, "fixture-worker", Lease, Now)).IsClaimed);
        }

        await using (var writeCtx = fixture.CreateContext())
        {
            var write = await HandoffStore(writeCtx, route, clock)
                .RecordOutcomeAsync(OutcomeRequest(conflictId, CreateTransportResult(SubmissionOutcome.Unknown)));
            Assert.Equal(Dispatch.AttemptOutcomeWriteStatus.Recorded, write.Status);
        }

        var messageId = await fixture.ScalarAsync<Guid>($"SELECT message_id FROM mailer_outbox WHERE id = '{conflictId}'");
        var recipientId = await fixture.ScalarAsync<Guid>($"SELECT recipient_id FROM mailer_outbox WHERE id = '{conflictId}'");
        await fixture.ExecuteAsync(
            $"""
            INSERT INTO mailer_delivery_events (
                id, event_id, schema_version, tenant_id, message_id, recipient_id, attempt_id,
                route_version_id, event_type, occurred_at, observed_at, provenance_class,
                source_namespace, source_event_id, quarantined, created_at)
            VALUES (
                '{Guid.NewGuid()}', 'evt-second-ns', '1', '{Scope.Tenant.Value}', '{messageId}', '{recipientId}', '{conflictId}',
                '{Route.Value}', {(int)DeliveryEventType.Unknown}, '{Now:O}', '{Now:O}', {(int)DeliveryProvenanceClass.ServerObserved},
                'second-handoff', '{conflictId:N}/unknown', false, '{Now:O}');
            """);

        await using (var conflictProofCtx = fixture.CreateContext())
        {
            var conflictProof = await HandoffStore(conflictProofCtx, route, clock).ProveCommittedHandoffAsync(conflictId);
            Assert.Equal(AttemptHandoffProofStatus.Contradictory, conflictProof.Status);
            Assert.False(conflictProof.IsProven);
        }
    }

    [Fact]
    public async Task ScopedOutboundLeaseConsumerAcknowledgesAfterCommittedProofAndResumesWithoutSecondSend()
    {
        var setup = await SeedSnapshotAsync(pin: false);
        Guid attemptId = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        DateTimeOffset currentNow = Now;
        var clock = new DelegateClock(() => currentNow);
        var localQueue = new LocalDispatchQueue(() => currentNow);
        var spyQueue = new SpyDispatchQueue(localQueue);
        var countingProtection = new CountingDataProtectionProvider(setup.DataProtection);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));

        // Real relay publishes the pinned dispatch to the broker queue.
        var relay = new ScopedOutboxRelay(setup.Contexts, spyQueue, Scope, Route, "relay-owner", Lease, clock);
        Assert.True((await relay.RunOnceAsync(currentNow)).Completed);

        // First consumer pass dispatches, commits, proves, but broker completion is unavailable.
        spyQueue.CompleteOverride = _ => Task.FromResult(new DispatchCompletionResult
        {
            Status = DispatchCompletionStatus.QueueUnavailable,
            DispatchId = "ignored",
            Reason = "Simulated broker outage."
        });

        var consumer1 = new ScopedOutboundLeaseConsumer(
            setup.Contexts, countingProtection, spyQueue, Scope, route, transport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-consumer-1", TimeSpan.FromSeconds(30), clock);

        var pass1 = await consumer1.RunOnceAsync(setup.Headers, "pg-worker-1", Lease, 1, Now.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.BrokerUnavailable, pass1.Status);
        Assert.False(pass1.BrokerAcknowledged);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(1, countingProtection.UnprotectCalls);
        Assert.Equal(attemptId, pass1.AttemptId);
        Assert.Equal(1L, pass1.BrokerFencingToken);
        Assert.Equal(1L, pass1.PostgresFence);
        Assert.Equal("pg-worker-1", pass1.PostgresLeaseOwner);
        Assert.NotEqual(attemptId.ToString("N"), pass1.BrokerDispatchId);
        Assert.NotEqual(pass1.PostgresLeaseOwner, pass1.BrokerLeaseId);

        // Advance past broker lease expiry so the broker redelivers with a NEW handle and FencingToken = 2.
        currentNow = Now.AddSeconds(31);
        spyQueue.CompleteOverride = null;

        // Fresh consumer instance (simulating restart) resumes acknowledgement from committed proof
        // without loading payload, invoking transport, or fabricating a provider receipt.
        var consumer2 = new ScopedOutboundLeaseConsumer(
            setup.Contexts, countingProtection, spyQueue, Scope, route, transport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-consumer-2", TimeSpan.FromSeconds(30), clock);

        var pass2 = await consumer2.RunOnceAsync(setup.Headers, "pg-worker-2", Lease, 1, Now.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.AcknowledgedFromCommittedProof, pass2.Status);
        Assert.True(pass2.BrokerAcknowledged);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, pass2.AcknowledgedOutcome);
        Assert.Equal(2L, pass2.BrokerFencingToken);
        Assert.Equal(1L, pass2.PostgresFence);
        Assert.Equal("pg-worker-1", pass2.PostgresLeaseOwner);
        Assert.NotEqual(pass1.BrokerLeaseId, pass2.BrokerLeaseId);
        Assert.Equal(1, transport.Calls);
        Assert.Equal(1, countingProtection.UnprotectCalls);
        Assert.Null(Assert.Single(spyQueue.CompletedRequests, r => r.FencingToken == 2).TransportReceiptId);

        // Duplicate completion on an already-completed broker lease is handled cleanly.
        var dupResult = await spyQueue.CompleteAsync(new DispatchCompletionRequest
        {
            DispatchId = pass2.BrokerDispatchId!,
            LeaseId = pass2.BrokerLeaseId!,
            FencingToken = pass2.BrokerFencingToken!.Value,
            Outcome = SubmissionOutcome.AcceptedByTransport
        }, CancellationToken.None);
        Assert.Equal(DispatchCompletionStatus.AlreadyCompleted, dupResult.Status);
    }

    [Fact]
    public async Task ScopedOutboundLeaseConsumerRecoversExpiredMarkedAttemptWithoutSnapshotAndProtectsForeignAttempts()
    {
        // 1. Expired marked attempt settles Unknown without snapshot input and acknowledges broker lease.
        var setup = await SeedSnapshotAsync(pin: false);
        Guid attemptId = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        DateTimeOffset currentNow = Now;
        var clock = new DelegateClock(() => currentNow);
        var localQueue = new LocalDispatchQueue(() => currentNow);
        var spyQueue = new SpyDispatchQueue(localQueue);
        var transport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));

        var relay = new ScopedOutboxRelay(setup.Contexts, spyQueue, Scope, Route, "relay-owner", Lease, clock);
        Assert.True((await relay.RunOnceAsync(currentNow)).Completed);

        // Mark attempt submit-fenced at T0 and let its Postgres lease expire at T0 + Lease.
        await using (var leaseCtx = fixture.CreateContext())
        {
            var leases = new AttemptLeaseStore(leaseCtx);
            Assert.True((await leases.ClaimAsync(attemptId, "crashed-pg-worker", Lease, currentNow)).IsClaimed);
            Assert.True((await leases.ReserveForSubmitAsync(attemptId, "crashed-pg-worker", 1, currentNow.AddSeconds(1))).IsReserved);
        }

        // Delete rendered payloads to prove recovery settles Unknown without snapshot input.
        await fixture.ExecuteAsync("DELETE FROM mailer_rendered_payloads;");
        currentNow = Now + Lease + TimeSpan.FromSeconds(5);

        var consumer = new ScopedOutboundLeaseConsumer(
            setup.Contexts, setup.DataProtection, spyQueue, Scope, route, transport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-recovery-consumer", TimeSpan.FromSeconds(30), clock);

        var recovered = await consumer.RunOnceAsync(setup.Headers, "pg-recovery-worker", Lease, 1, Now.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.AcknowledgedFromRecovery, recovered.Status);
        Assert.True(recovered.RecoveryAttempted);
        Assert.True(recovered.BrokerAcknowledged);
        Assert.Equal(SubmissionOutcome.Unknown, recovered.AcknowledgedOutcome);
        Assert.Equal(2L, recovered.PostgresFence);
        Assert.Equal("pg-recovery-worker", recovered.PostgresLeaseOwner);
        Assert.Equal(0, transport.Calls);

        // Redelivery of an already-committed Unknown attempt also acknowledges from committed proof without transport.
        var replayed = await spyQueue.EnqueueAsync(new DispatchEnqueueRequest
        {
            DispatchKey = $"unknown-replay-{attemptId:N}",
            TenantId = Scope.Tenant.Value,
            MessageId = Guid.NewGuid().ToString("N"),
            AttemptId = attemptId.ToString("N"),
            RouteVersionId = Route.Value,
            RecipientId = Guid.NewGuid().ToString("N"),
            ContentHash = "hash",
            NotBefore = currentNow
        }, CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, replayed.Status);

        var replayResult = await consumer.RunOnceAsync(setup.Headers, "pg-recovery-worker-2", Lease, 1, Now.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.AcknowledgedFromCommittedProof, replayResult.Status);
        Assert.True(replayResult.BrokerAcknowledged);
        Assert.Equal(SubmissionOutcome.Unknown, replayResult.AcknowledgedOutcome);
        Assert.Equal(0, transport.Calls);

        // 2. A broker that incorrectly labels a foreign attempt must never change that attempt's database fence.
        var foreignScope = Scope.Create(TenantId.Create("globex"), Scope.App, Scope.Stream);
        var foreignEntry = await SeedDispatchAsync(foreignScope, currentNow, bindSender: false);
        await using (var foreignCtx = fixture.CreateContext())
        {
            var foreignLeases = new AttemptLeaseStore(foreignCtx);
            Assert.True((await foreignLeases.ClaimAsync(foreignEntry.DispatchId, "foreign-worker", Lease, currentNow)).IsClaimed);
            Assert.True((await foreignLeases.ReserveForSubmitAsync(foreignEntry.DispatchId, "foreign-worker", 1, currentNow.AddSeconds(1))).IsReserved);
        }

        currentNow = currentNow + Lease + TimeSpan.FromSeconds(5);
        spyQueue.ClaimOverride = () => Task.FromResult(new DispatchClaimResult
        {
            Status = DispatchClaimStatus.Claimed,
            Lease = new DispatchLease
            {
                DispatchId = "forged-broker-dispatch",
                LeaseId = "forged-broker-lease",
                FencingToken = 77,
                AttemptId = foreignEntry.DispatchId.ToString("N"),
                RouteVersionId = Route.Value,
                ExpiresAt = currentNow.AddSeconds(30)
            }
        });

        var forgedResult = await consumer.RunOnceAsync(setup.Headers, "pg-recovery-worker-3", Lease, 1, currentNow.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.NotAcknowledged, forgedResult.Status);
        Assert.False(forgedResult.BrokerAcknowledged);
        Assert.False(forgedResult.RecoveryAttempted);
        Assert.DoesNotContain(spyQueue.CompletedRequests, r => r.DispatchId == "forged-broker-dispatch");

        await using (var verifyForeignCtx = fixture.CreateContext())
        {
            var foreignLease = Assert.IsType<AttemptLease>(await new AttemptLeaseStore(verifyForeignCtx).GetLeaseAsync(foreignEntry.DispatchId));
            Assert.Equal(1L, foreignLease.Fence);
            Assert.Equal("foreign-worker", foreignLease.LeaseOwner);
        }
    }

    [Fact]
    public async Task ScopedOutboundLeaseConsumerNeverAcknowledgesUnsettledConcurrentUncommittedFailureOrCancellation()
    {
        var setup = await SeedSnapshotAsync(pin: false);
        Guid attemptId = Guid.ParseExact(setup.Lease.AttemptId, "N");
        await using var routeCtx = fixture.CreateContext();
        var route = Assert.IsType<RouteVersion>(await new RouteVersionStore(routeCtx).FindUsableAsync(Scope, SenderId, Route));

        DateTimeOffset currentNow = Now;
        var clock = new DelegateClock(() => currentNow);
        var localQueue = new LocalDispatchQueue(() => currentNow);
        var spyQueue = new SpyDispatchQueue(localQueue);
        var relay = new ScopedOutboxRelay(setup.Contexts, spyQueue, Scope, Route, "relay-owner", Lease, clock);
        Assert.True((await relay.RunOnceAsync(currentNow)).Completed);

        // 1. Transient failure keeps broker message visible without acknowledging.
        var failingTransport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.NotAcceptedTransient)));
        var consumer = new ScopedOutboundLeaseConsumer(
            setup.Contexts, setup.DataProtection, spyQueue, Scope, route, failingTransport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-fail-consumer", TimeSpan.FromSeconds(30), clock);

        var transientResult = await consumer.RunOnceAsync(setup.Headers, "pg-fail-worker", Lease, 1, Now.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.NotAcknowledged, transientResult.Status);
        Assert.False(transientResult.BrokerAcknowledged);
        Assert.Empty(spyQueue.CompletedRequests);

        // 2. Concurrent uncommitted outcome on another connection must not acknowledge until committed.
        currentNow = Now.AddSeconds(31);
        var setup2 = await SeedSnapshotAsync(pin: false, seedRoute: false);
        Guid concurrentId = Guid.ParseExact(setup2.Lease.AttemptId, "N");
        var concurrentQueue = new SpyDispatchQueue(new LocalDispatchQueue(() => currentNow));
        var concurrentRelay = new ScopedOutboxRelay(setup2.Contexts, concurrentQueue, Scope, Route, "relay-owner-2", Lease, clock);
        Assert.True((await concurrentRelay.RunOnceAsync(currentNow)).Completed);

        await using (var claimCtx = fixture.CreateContext())
        {
            Assert.True((await new AttemptLeaseStore(claimCtx).ClaimAsync(concurrentId, "concurrent-worker", Lease, currentNow)).IsClaimed);
        }

        // Open an independent uncommitted transaction that marks mailer_attempt_leases terminal and inserts the event.
        await using (var uncommittedCtx = fixture.CreateContext())
        {
            await using var tx = await uncommittedCtx.Database.BeginTransactionAsync();
            var msgId = await fixture.ScalarAsync<Guid>($"SELECT message_id FROM mailer_outbox WHERE id = '{concurrentId}'");
            var recId = await fixture.ScalarAsync<Guid>($"SELECT recipient_id FROM mailer_outbox WHERE id = '{concurrentId}'");
            await uncommittedCtx.Database.ExecuteSqlRawAsync(
                """
                UPDATE mailer_attempt_leases
                SET state = 1, completed_at = {0}, terminal_outcome = 2
                WHERE attempt_id = {1};
                """,
                currentNow.UtcDateTime, concurrentId);
            await uncommittedCtx.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO mailer_delivery_events (
                    id, event_id, schema_version, tenant_id, message_id, recipient_id, attempt_id,
                    route_version_id, event_type, occurred_at, observed_at, provenance_class,
                    source_namespace, source_event_id, quarantined, created_at)
                VALUES (
                    {0}, 'evt-concurrent', '1', {1}, {2}, {3}, {4},
                    {5}, 6, {6}, {6}, 0,
                    'fixture-handoff', {7}, false, {6});
                """,
                Guid.NewGuid(), Scope.Tenant.Value, msgId, recId, concurrentId,
                Route.Value, currentNow.UtcDateTime, $"{concurrentId:N}/unknown");

            // While uncommitted, fresh non-enlisted proof sees Unsettled and consumer does NOT acknowledge.
            await using var checkCtx = fixture.CreateContext();
            var uncommittedProof = await HandoffStore(checkCtx, route, clock).ProveCommittedHandoffAsync(concurrentId);
            Assert.Equal(AttemptHandoffProofStatus.Unsettled, uncommittedProof.Status);

            var noOpTransport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.NotAcceptedTransient)));
            var uncommittedConsumer = new ScopedOutboundLeaseConsumer(
                setup2.Contexts, setup2.DataProtection, concurrentQueue, Scope, route, noOpTransport,
                new RoutePauseService(clock), new RouteHealthService(clock),
                "fixture-handoff", "fixture-feedback", "broker-concurrent-1", TimeSpan.FromSeconds(30), clock);

            var uncommittedResult = await uncommittedConsumer.RunOnceAsync(setup2.Headers, "pg-concurrent-1", Lease, 1, currentNow.AddMinutes(30));
            Assert.Equal(OutboundLeaseConsumerStatus.NotAcknowledged, uncommittedResult.Status);
            Assert.False(uncommittedResult.BrokerAcknowledged);
            Assert.Equal(0, noOpTransport.Calls);

            await tx.CommitAsync();
        }

        // Now that the independent commit is visible, redelivery proves and acknowledges without invoking transport.
        currentNow = currentNow.AddSeconds(31);
        var committedTransport = new CallbackTransport(_ => Task.FromResult(CreateTransportResult(SubmissionOutcome.AcceptedByTransport)));
        var committedConsumer = new ScopedOutboundLeaseConsumer(
            setup2.Contexts, setup2.DataProtection, concurrentQueue, Scope, route, committedTransport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-concurrent-2", TimeSpan.FromSeconds(30), clock);

        var committedResult = await committedConsumer.RunOnceAsync(setup2.Headers, "pg-concurrent-2", Lease, 1, currentNow.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.AcknowledgedFromCommittedProof, committedResult.Status);
        Assert.True(committedResult.BrokerAcknowledged);
        Assert.Equal(SubmissionOutcome.Unknown, committedResult.AcknowledgedOutcome);
        Assert.Equal(0, committedTransport.Calls);

        // 3. Database failure and cancellation never acknowledge.
        var failingFactory = new FailingNthContextFactory(setup2.Contexts, () => true);
        var dbFailConsumer = new ScopedOutboundLeaseConsumer(
            failingFactory, setup2.DataProtection, concurrentQueue, Scope, route, committedTransport,
            new RoutePauseService(clock), new RouteHealthService(clock),
            "fixture-handoff", "fixture-feedback", "broker-dbfail", TimeSpan.FromSeconds(30), clock);

        currentNow = currentNow.AddSeconds(31);
        var reQueued = await concurrentQueue.EnqueueAsync(new DispatchEnqueueRequest
        {
            DispatchKey = $"dbfail-{concurrentId:N}",
            TenantId = Scope.Tenant.Value,
            MessageId = Guid.NewGuid().ToString("N"),
            AttemptId = concurrentId.ToString("N"),
            RouteVersionId = Route.Value,
            RecipientId = Guid.NewGuid().ToString("N"),
            ContentHash = "hash",
            NotBefore = currentNow
        }, CancellationToken.None);
        Assert.Equal(DispatchEnqueueStatus.Enqueued, reQueued.Status);

        var dbFailResult = await dbFailConsumer.RunOnceAsync(setup2.Headers, "pg-dbfail", Lease, 1, currentNow.AddMinutes(30));
        Assert.Equal(OutboundLeaseConsumerStatus.NotAcknowledged, dbFailResult.Status);
        Assert.False(dbFailResult.BrokerAcknowledged);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            committedConsumer.RunOnceAsync(setup2.Headers, "pg-cancel", Lease, 1, currentNow.AddMinutes(30), cts.Token));
    }

    private static AttemptHandoffStore HandoffStore(MailerDbContext context, RouteVersion route, TimeProvider clock) =>
        new(context, route, "fixture-handoff", "fixture-feedback", clock);

    private static Dispatch.AttemptOutcomeWriteRequest OutcomeRequest(Guid attempt, SubmissionResult result) =>
        new(attempt, 1, "fixture-worker", Now,
            result.Outcome == SubmissionOutcome.AcceptedByTransport
                ? Dispatch.PersistedAttemptOutcome.AcceptedByTransport : Dispatch.PersistedAttemptOutcome.Unknown,
            result);

    private static SubmissionResult CreateTransportResult(SubmissionOutcome outcome) => new()
    {
        Outcome = outcome,
        TransportInstanceId = "loopback",
        TransportReceiptId = outcome == SubmissionOutcome.AcceptedByTransport ? "fixture-receipt" : null,
    };

    private async Task<SnapshotFixture> SeedSnapshotAsync(bool pin = true, bool protect = true, int maxPayloadBytes = 8192, bool seedRoute = true, string transportKey = "fake")
    {
        var provider = new EphemeralDataProtectionProvider();
        var rendered = CreateRenderedSnapshot(Scope);
        var entry = await SeedDispatchAsync(Scope, Now.AddMinutes(-2), bindSender: true);
        if (protect)
        {
            await SeedProtectedPayloadAsync(Scope, entry.MessageId, rendered, provider, Scope, Now.AddMinutes(-2));
        }

        if (seedRoute)
        {
            await SeedRouteAsync(maxPayloadBytes: maxPayloadBytes, transportKey: transportKey);
        }
        var queue = new RecordingQueue(_ => Task.FromResult(DispatchEnqueueStatus.Enqueued));
        if (pin)
        {
            Assert.True((await CreateRelay(queue).RunOnceAsync(Now)).Completed);
        }

        var lease = new DispatchLease
        {
            DispatchId = "broker-dispatch",
            LeaseId = "broker-lease",
            FencingToken = 9,
            AttemptId = entry.DispatchId.ToString("N"),
            RouteVersionId = Route.Value,
            ExpiresAt = Now + Lease,
        };
        var headers = new PinnedTransactionalHeaders
        {
            Scope = Scope,
            SenderId = SenderId,
            RouteVersion = Route,
            RouteOptionsRef = "fixture/options",
            TemplateId = rendered.Template.Template.TemplateId,
            TemplateVersion = rendered.Template.Version,
            TemplateContentHash = rendered.Template.ContentHash,
            MailClass = UnsubscribeMailClass.Transactional,
            From = "sender@fixture.invalid",
            EnvelopeFrom = "bounce@fixture.invalid",
            Subject = "Welcome",
            MessageIdDomain = "fixture.invalid",
        };
        var contexts = new ContextFactory(fixture);
        return new SnapshotFixture(lease, headers, rendered, contexts, CreatePayloadReader(contexts, provider), queue, provider);
    }

    private static PinnedAttemptSnapshotStore MakeSnapshotStore(
        SnapshotFixture fixture, DispatchLease lease, Scope scope, PinnedTransactionalHeaders headers,
        TimeProvider clock, DateTimeOffset? retryExpiresAt = null) =>
        new(fixture.Contexts, fixture.Payloads, lease, scope, headers, 1, retryExpiresAt ?? Now.AddMinutes(30), clock);

    private static DispatchWorker CreateWorker(IAttemptSnapshotStore snapshots, RecordingDispatchPorts ports, TimeProvider time) =>
        new(ports, snapshots, ports, ports, ports, new RoutePauseService(time), new RouteHealthService(time), time);

    private sealed record SnapshotFixture(
        DispatchLease Lease, PinnedTransactionalHeaders Headers, RenderedContent Rendered,
        ContextFactory Contexts, PinnedDispatchPayloadReader Payloads, RecordingQueue Queue,
        IDataProtectionProvider DataProtection);

    private sealed class DispatchClock(DateTimeOffset current, DateTimeOffset? later = null, Action? onSecondRead = null) : TimeProvider
    {
        private int _reads;
        public override DateTimeOffset GetUtcNow()
        {
            int read = _reads++;
            if (read == 1)
            {
                onSecondRead?.Invoke();
            }

            return read == 0 ? current : later ?? current;
        }
    }

    private sealed class RecordingDispatchPorts(AttemptLeaseStore? durableLeases = null,
        SubmissionOutcome outcome = SubmissionOutcome.AcceptedByTransport) : IAttemptLeaseStore, Dispatch.IDispatchAdmissionStore,
        Dispatch.IAttemptOutcomeStore, IEmailTransport
    {
        private AttemptLeaseSnapshot? _lease;
        public List<string> Calls { get; } = [];
        public List<TransportSubmission> Submissions { get; } = [];

        public async Task<AttemptLeaseClaimResult> ClaimAsync(Guid attemptId, string leaseOwner, TimeSpan leaseDuration,
            DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            Calls.Add("claim");
            if (durableLeases is null)
            {
                _lease = new AttemptLeaseSnapshot(attemptId, leaseOwner, 1, now + leaseDuration, false);
                return new AttemptLeaseClaimResult(true, _lease, null);
            }

            var claim = await durableLeases.ClaimAsync(attemptId, leaseOwner, leaseDuration, now, cancellationToken);
            _lease = claim.Lease is { } lease
                ? new AttemptLeaseSnapshot(lease.AttemptId, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, lease.IsTerminal)
                : null;
            return new AttemptLeaseClaimResult(claim.IsClaimed, _lease, claim.Reason);
        }

        public Task<Dispatch.AdmissionSnapshot> ReadSnapshotAsync(Dispatch.AdmissionRequest request, DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("admit");
            var lease = Assert.IsType<AttemptLeaseSnapshot>(_lease);
            return Task.FromResult(new Dispatch.AdmissionSnapshot(true, lease.LeaseOwner, lease.Fence, lease.LeaseExpiresAt, false, []));
        }

        public Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            Calls.Add("submit");
            Submissions.Add(request);
            return Task.FromResult(CreateTransportResult(outcome));
        }

        public Task<Dispatch.AttemptOutcomeWriteResult> RecordOutcomeAsync(Dispatch.AttemptOutcomeWriteRequest request,
            CancellationToken cancellationToken = default)
        {
            Calls.Add("persist");
            var lease = Assert.IsType<AttemptLeaseSnapshot>(_lease);
            var evidence = new Dispatch.PersistedAttemptEvidence(request.AttemptId, request.Outcome, request.Fence,
                request.LeaseOwner, Now, lease.LeaseExpiresAt, request.ObservedAt);
            return Task.FromResult(new Dispatch.AttemptOutcomeWriteResult(Dispatch.AttemptOutcomeWriteStatus.Recorded,
                request.AttemptId, null, evidence));
        }

        public Task<AttemptLeaseSnapshot?> ReadAsync(Guid attemptId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Dispatch does not use the recovery read.");

        public Task<AttemptLeaseWriteResult> CompleteAsync(Guid attemptId, AttemptRecoveryOutcome outcome, long fence,
            DateTimeOffset now, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("The outcome port records dispatch completion.");
    }

    private ScopedOutboxRelay CreateRelay(RecordingQueue queue, TimeProvider? clock = null) =>
        new(new ContextFactory(fixture), queue, Scope, Route, "fixture-relay", Lease, clock);

    private static PinnedDispatchPayloadReader CreatePayloadReader(
        IDbContextFactory<MailerDbContext> contexts,
        IDataProtectionProvider provider) =>
        new(contexts, new ProtectedRenderSnapshotReader(contexts, provider));

    private static RenderedContent CreateRenderedSnapshot(Scope scope)
    {
        var definition = TemplateDomain.TemplateDefinition.Create("welcome", scope, Now.AddDays(-10));
        var draft = TemplateDomain.TemplateVersion.CreateDraft(definition, 1, "Hello {{Name}}", Now.AddDays(-10));
        var published = TemplateDomain.TemplateVersion.Publish(draft, "fixture-approver", scope, Now.AddDays(-9));
        var schema = TemplateVariableSchema.Create(
        [
            TemplateVariableDefinition.Create("Name", TemplateVariableType.String, true, 64)
        ]);
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Name"] = "Ada"
        };
        return new RenderSnapshotService().Render(published, schema, variables);
    }

    private async Task SeedProtectedPayloadAsync(
        Scope messageScope,
        Guid messageId,
        RenderedContent rendered,
        IDataProtectionProvider provider,
        Scope protectorScope,
        DateTimeOffset renderedAt,
        Guid? protectorMessageId = null)
    {
        byte[] plaintext = RenderSnapshotEnvelope.Serialize(rendered);
        byte[] ciphertext;
        try
        {
            var protector = provider.CreateProtector(
                ProtectedRenderSnapshotReader.ProtectionVersion,
                protectorScope.Tenant.Value,
                protectorScope.App.Value,
                protectorScope.Stream.Value,
                (protectorMessageId ?? messageId).ToString("N"));
            ciphertext = protector.Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        await using var context = fixture.CreateContext();
        await new RetentionStore(context).StoreEncryptedPayloadAsync(
            messageId,
            messageScope,
            ciphertext,
            ProtectedRenderSnapshotReader.ProtectionVersion,
            renderedAt.ToUniversalTime());
    }

    private async Task SeedRouteAsync(bool enabled = true, int maxPayloadBytes = 8192, string transportKey = "fake")
    {
        await using var context = fixture.CreateContext();
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var version = RouteVersion.Create(Route, Scope, sender, transportKey, "loopback", "fixture/ref", "fixture/options",
            RouteLimits.Create(1, maxPayloadBytes), RouteVerificationState.Verified, enabled);
        Assert.True(await new RouteVersionStore(context).TryInsertAsync(version, SenderId));
    }

    private async Task<(Guid MessageId, Guid RecipientId, Guid DispatchId)> SeedDispatchAsync(
        Scope scope, DateTimeOffset createdAt, bool bindSender = false)
    {
        var recipient = Recipient.Create("recipient@fixture.invalid", 0, createdAt);
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var message = Message.Create(scope, sender, "template", 1, new Dictionary<string, string>(), [recipient],
            Now.AddHours(1), createdAt);
        await using var context = fixture.CreateContext();
        var store = new IntakeStore(context);
        string idempotencyKey = $"relay-fixture-{message.Id:N}";
        var result = bindSender
            ? await store.SubmitWithVerifiedSenderAsync(message, SenderId, idempotencyKey, Now.AddDays(1), createdAt)
            : await store.SubmitAsync(message, idempotencyKey, Now.AddDays(1), createdAt);
        Assert.True(result.IsNew);
        var dispatchId = await fixture.ScalarAsync<Guid>($"SELECT id FROM mailer_outbox WHERE message_id = '{message.Id}';");
        Assert.NotEqual(Guid.Empty, dispatchId);
        return (message.Id, recipient.Id, dispatchId);
    }

    private Task<int> StateAsync(Guid dispatchId) =>
        fixture.ScalarAsync<int>($"SELECT state FROM mailer_outbox WHERE id = '{dispatchId}';");

    private async Task<RouteVersionId?> PinnedAsync(Guid dispatchId)
    {
        await using var context = fixture.CreateContext();
        return await new OutboxRouteStore(context).FindPinnedAsync(Scope, dispatchId);
    }

    private sealed class ContextFactory(IntakeMigrationFixture source) : IDbContextFactory<MailerDbContext>
    {
        public MailerDbContext CreateDbContext() => source.CreateContext();
    }

    private sealed class FailingNthContextFactory(IDbContextFactory<MailerDbContext> inner, Func<bool> shouldFail)
        : IDbContextFactory<MailerDbContext>
    {
        public MailerDbContext CreateDbContext()
        {
            if (shouldFail())
            {
                throw new InvalidOperationException("Simulated persistence failure.");
            }

            return inner.CreateDbContext();
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private sealed class RecordingQueue(Func<DispatchEnqueueRequest, Task<DispatchEnqueueStatus>> enqueue) : IDispatchQueue
    {
        public List<DispatchEnqueueRequest> Requests { get; } = [];

        public async Task<DispatchEnqueueResult> EnqueueAsync(DispatchEnqueueRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return new DispatchEnqueueResult
            {
                DispatchId = request.AttemptId,
                Status = await enqueue(request)
            };
        }

        public Task<DispatchClaimResult> ClaimAsync(
            string tenantId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This fixture queue only records publication.");

        public Task<DispatchCompletionResult> CompleteAsync(DispatchCompletionRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("This fixture queue only records publication.");
    }

    private sealed class CountingContextFactory(IDbContextFactory<MailerDbContext> inner) : IDbContextFactory<MailerDbContext>
    {
        public int Calls { get; private set; }

        public MailerDbContext CreateDbContext()
        {
            Calls++;
            return inner.CreateDbContext();
        }
    }

    private sealed class CountingDataProtectionProvider(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public int UnprotectCalls { get; private set; }

        public IDataProtector CreateProtector(string purpose) =>
            new CountingProtector(inner.CreateProtector(purpose), () => UnprotectCalls++);

        private sealed class CountingProtector(IDataProtector inner, Action onUnprotect) : IDataProtector
        {
            public IDataProtector CreateProtector(string purpose) =>
                new CountingProtector(inner.CreateProtector(purpose), onUnprotect);

            public byte[] Protect(byte[] plaintext) => inner.Protect(plaintext);

            public byte[] Unprotect(byte[] protectedData)
            {
                onUnprotect();
                return inner.Unprotect(protectedData);
            }
        }
    }

    private sealed class CallbackTransport(Func<TransportSubmission, Task<SubmissionResult>> handler) : IEmailTransport
    {
        public int Calls { get; private set; }

        public async Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
        {
            Calls++;
            return await handler(request).ConfigureAwait(false);
        }
    }

    private sealed class FixedAdmissionStore(bool allowed, string owner, long fence, DateTimeOffset expiresAt)
        : Dispatch.IDispatchAdmissionStore
    {
        public Task<Dispatch.AdmissionSnapshot> ReadSnapshotAsync(Dispatch.AdmissionRequest request, DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new Dispatch.AdmissionSnapshot(allowed, owner, fence, expiresAt, false, []));
    }

    private sealed class DelegateClock(Func<DateTimeOffset> getNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => getNow();
    }

    private sealed class PostReserveActionFence(IAttemptSubmitFence inner, Action onReserved) : IAttemptSubmitFence
    {
        public async Task<AttemptSubmitFenceResult> ReserveForSubmitAsync(
            Guid attemptId, string leaseOwner, long fence, DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            var result = await inner.ReserveForSubmitAsync(attemptId, leaseOwner, fence, now, cancellationToken);
            if (result.IsReserved)
            {
                onReserved();
            }

            return result;
        }
    }

    private sealed class SpyDispatchQueue(IDispatchQueue inner) : IDispatchQueue
    {
        public Func<Task<DispatchClaimResult>>? ClaimOverride { get; set; }
        public Func<DispatchCompletionRequest, Task<DispatchCompletionResult>>? CompleteOverride { get; set; }
        public List<DispatchCompletionRequest> CompletedRequests { get; } = [];

        public Task<DispatchEnqueueResult> EnqueueAsync(DispatchEnqueueRequest request, CancellationToken cancellationToken) =>
            inner.EnqueueAsync(request, cancellationToken);

        public Task<DispatchClaimResult> ClaimAsync(string tenantId, string leaseOwner, TimeSpan leaseDuration, CancellationToken cancellationToken) =>
            ClaimOverride is not null ? ClaimOverride() : inner.ClaimAsync(tenantId, leaseOwner, leaseDuration, cancellationToken);

        public async Task<DispatchCompletionResult> CompleteAsync(DispatchCompletionRequest request, CancellationToken cancellationToken)
        {
            CompletedRequests.Add(request);
            return CompleteOverride is not null
                ? await CompleteOverride(request).ConfigureAwait(false)
                : await inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    // --- MLR-0338: LocalOutboundWorkerHost executable & fixture integration tests ---

    [Fact]
    public async Task LocalOutboundWorkerHost_RunOnce_Through_Program_Delivers_Fake_And_Records_Atomic_Handoff()
    {
        DateTimeOffset seededAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        string appName = "mailer-local-fixture-test";
        string keyRingDir = CreateTempKeyRingDirectory(appName);

        try
        {
            IDataProtectionProvider provider = DataProtectionProvider.Create(
                new DirectoryInfo(keyRingDir),
                builder => builder.SetApplicationName(appName));

            await SeedFakeRouteAsync("fake", FakeEmailTransport.DefaultTransportInstanceId, enabled: true);
            var seeded = await SeedDispatchWithRecipientAsync(Scope, "recipient@fixture.invalid", seededAt, bindSender: true);
            var rendered = CreateRenderedSnapshot(Scope);
            await SeedProtectedPayloadAsync(Scope, seeded.MessageId, rendered, provider, Scope, seededAt);

            Dictionary<string, string?> envSettings = BuildWorkerEnvSettings(keyRingDir, appName, runOnce: true);
            (int exitCode, string stdout, string stderr) = await RunWorkerProcessAsync(envSettings);

            Assert.Equal(0, exitCode);
            Assert.Equal(string.Empty, stderr);
            Assert.Contains("Local fixture worker active", stdout);
            Assert.Contains("Local fixture dispatch acknowledged: status=AcknowledgedFromDispatch, outcome=AcceptedByTransport.", stdout);
            Assert.DoesNotContain("recipient@fixture.invalid", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("fake-receipt-", stdout, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(fixture.ConnectionString, stdout, StringComparison.Ordinal);

            Assert.Equal((int)OutboxState.Sent, await StateAsync(seeded.DispatchId));
            Assert.True(await fixture.ScalarAsync<bool>(
                $"SELECT submit_fenced_at IS NOT NULL AND state = 1 AND terminal_outcome IS NOT NULL FROM mailer_attempt_leases WHERE attempt_id = '{seeded.DispatchId}';"));
            Assert.Equal(1L, await fixture.ScalarAsync<long>(
                $"SELECT count(*) FROM mailer_delivery_events WHERE attempt_id = '{seeded.DispatchId}';"));
        }
        finally
        {
            Directory.Delete(keyRingDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalOutboundWorkerHost_Refuses_Persisted_Ses_Route_Before_Constructing_Transport()
    {
        string appName = "mailer-local-fixture-test";
        string keyRingDir = CreateTempKeyRingDirectory(appName);

        try
        {
            CreateTempKeyRingFile(keyRingDir, appName);
            await SeedFakeRouteAsync("ses-v2", FakeEmailTransport.DefaultTransportInstanceId, enabled: true);

            Dictionary<string, string?> envSettings = BuildWorkerEnvSettings(keyRingDir, appName, runOnce: true);
            (int exitCode, string stdout, string stderr) = await RunWorkerProcessAsync(envSettings);

            Assert.Equal(2, exitCode);
            Assert.Contains("uses transport key 'ses-v2', not 'fake'", stderr);
            Assert.DoesNotContain("Local fixture worker active", stdout);
        }
        finally
        {
            Directory.Delete(keyRingDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalOutboundWorkerHost_Refuses_Real_Persisted_Recipient_Before_Reservation()
    {
        DateTimeOffset seededAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        string appName = "mailer-local-fixture-test";
        string keyRingDir = CreateTempKeyRingDirectory(appName);

        try
        {
            IDataProtectionProvider provider = DataProtectionProvider.Create(
                new DirectoryInfo(keyRingDir),
                builder => builder.SetApplicationName(appName));

            await SeedFakeRouteAsync("fake", FakeEmailTransport.DefaultTransportInstanceId, enabled: true);
            var seeded = await SeedDispatchWithRecipientAsync(Scope, "ceo@gmail.com", seededAt, bindSender: true);
            var rendered = CreateRenderedSnapshot(Scope);
            await SeedProtectedPayloadAsync(Scope, seeded.MessageId, rendered, provider, Scope, seededAt);

            Dictionary<string, string?> settings = BuildWorkerConfigSettings(keyRingDir, appName, runOnce: true);
            using var output = new StringWriter();
            IReadOnlyList<LocalFixturePassSummary> passes = await LocalOutboundWorkerHost.RunAsync(
                settings,
                output: output);

            LocalFixturePassSummary pass = Assert.Single(passes);
            Assert.False(pass.BrokerAcknowledged);
            Assert.Equal(OutboundLeaseConsumerStatus.NotAcknowledged, pass.ConsumerStatus);
            Assert.True(await fixture.ScalarAsync<bool>(
                $"SELECT submit_fenced_at IS NULL AND state = 0 AND terminal_outcome IS NULL FROM mailer_attempt_leases WHERE attempt_id = '{seeded.DispatchId}';"));
            Assert.Equal(0L, await fixture.ScalarAsync<long>(
                $"SELECT count(*) FROM mailer_delivery_events WHERE attempt_id = '{seeded.DispatchId}';"));
        }
        finally
        {
            Directory.Delete(keyRingDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalOutboundWorkerHost_Refuses_Route_Disabled_Between_Startup_And_Final_Admission()
    {
        DateTimeOffset seededAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        string appName = "mailer-local-fixture-test";
        string keyRingDir = CreateTempKeyRingDirectory(appName);

        try
        {
            IDataProtectionProvider provider = DataProtectionProvider.Create(
                new DirectoryInfo(keyRingDir),
                builder => builder.SetApplicationName(appName));

            RouteVersion trustedRoute = await SeedFakeRouteAsync("fake", FakeEmailTransport.DefaultTransportInstanceId, enabled: true);
            var seeded = await SeedDispatchWithRecipientAsync(Scope, "recipient@fixture.invalid", seededAt, bindSender: true);
            var rendered = CreateRenderedSnapshot(Scope);
            await SeedProtectedPayloadAsync(Scope, seeded.MessageId, rendered, provider, Scope, seededAt);

            var queue = new LocalDispatchQueue(() => DateTimeOffset.UtcNow);
            var relay = new ScopedOutboxRelay(
                new ContextFactory(fixture),
                queue,
                Scope,
                Route,
                "local-fixture-worker",
                TimeSpan.FromSeconds(30));
            OutboxRelayResult relayResult = await relay.RunOnceAsync(DateTimeOffset.UtcNow);
            Assert.True(relayResult.Published);
            DispatchClaimResult claimed = await queue.ClaimAsync(Scope.Tenant.Value, "local-fixture-worker", TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.Equal(DispatchClaimStatus.Claimed, claimed.Status);

            var fakeTransport = new FakeEmailTransport(FakeEmailTransport.DefaultTransportInstanceId, allowNonFixtureAddresses: false);
            var pauses = new RoutePauseService(TimeProvider.System);
            var dispatch = new ScopedOutboundDispatch(
                new ContextFactory(fixture),
                provider,
                Scope,
                trustedRoute,
                fakeTransport,
                pauses,
                new RouteHealthService(TimeProvider.System),
                "handoff/fixture",
                "callback/fixture");

            pauses.PauseRoute(trustedRoute, "operator", "fixture-pause");

            DispatchWorkerResult result = await dispatch.RunOnceAsync(
                claimed.Lease!,
                new PinnedTransactionalHeaders
                {
                    Scope = Scope,
                    SenderId = SenderId,
                    RouteVersion = Route,
                    RouteOptionsRef = "fixture/options",
                    TemplateId = rendered.Template.Template.TemplateId,
                    TemplateVersion = rendered.Template.Version,
                    TemplateContentHash = rendered.Template.ContentHash,
                    MailClass = UnsubscribeMailClass.Transactional,
                    From = "sender@fixture.test",
                    EnvelopeFrom = "bounce@fixture.test",
                    ReplyTo = "reply@fixture.test",
                    Subject = "Fixture subject",
                    MessageIdDomain = "fixture.test"
                },
                "local-fixture-worker",
                TimeSpan.FromSeconds(30),
                attemptNumber: 1,
                retryExpiresAt: DateTimeOffset.UtcNow.AddMinutes(5));

            Assert.Equal(DispatchWorkerStatus.Denied, result.Status);
            Assert.Empty(fakeTransport.ReceivedRequests);
            Assert.True(await fixture.ScalarAsync<bool>(
                $"SELECT submit_fenced_at IS NULL FROM mailer_attempt_leases WHERE attempt_id = '{seeded.DispatchId}';"));
        }
        finally
        {
            Directory.Delete(keyRingDir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalOutboundWorkerHost_Stops_Cleanly_On_Cancellation_With_Bounded_Polling()
    {
        string appName = "mailer-local-fixture-test";
        string keyRingDir = CreateTempKeyRingDirectory(appName);

        try
        {
            CreateTempKeyRingFile(keyRingDir, appName);
            await SeedFakeRouteAsync("fake", FakeEmailTransport.DefaultTransportInstanceId, enabled: true);

            Dictionary<string, string?> settings = BuildWorkerConfigSettings(keyRingDir, appName, runOnce: false);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            using var output = new StringWriter();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => LocalOutboundWorkerHost.RunAsync(settings, output: output, cancellationToken: cts.Token));
        }
        finally
        {
            Directory.Delete(keyRingDir, recursive: true);
        }
    }

    private static string CreateTempKeyRingDirectory(string appName)
    {
        string dir = Path.Combine(Path.GetTempPath(), "mailer-relay-keyring-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        CreateTempKeyRingFile(dir, appName);
        return dir;
    }

    private static void CreateTempKeyRingFile(string dir, string appName)
    {
        IDataProtectionProvider provider = DataProtectionProvider.Create(
            new DirectoryInfo(dir),
            builder => builder.SetApplicationName(appName));
        provider.CreateProtector("mailer/test-init").Protect([1, 2, 3]);
    }

    private async Task<RouteVersion> SeedFakeRouteAsync(string transportKey, string instanceId, bool enabled)
    {
        await using var context = fixture.CreateContext();
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var version = RouteVersion.Create(
            Route,
            Scope,
            sender,
            transportKey,
            instanceId,
            "fixture/ref",
            "fixture/options",
            RouteLimits.Create(1, 8192),
            RouteVerificationState.Verified,
            enabled);
        Assert.True(await new RouteVersionStore(context).TryInsertAsync(version, SenderId));
        return version;
    }

    private async Task<(Guid MessageId, Guid RecipientId, Guid DispatchId)> SeedDispatchWithRecipientAsync(
        Scope scope, string recipientAddress, DateTimeOffset createdAt, bool bindSender)
    {
        var recipient = Recipient.Create(recipientAddress, 0, createdAt);
        var sender = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim");
        var message = Message.Create(
            scope,
            sender,
            "template",
            1,
            new Dictionary<string, string>(),
            [recipient],
            createdAt.AddHours(1),
            createdAt);
        await using var context = fixture.CreateContext();
        var store = new IntakeStore(context);
        string idempotencyKey = $"relay-fixture-{message.Id:N}";
        var result = bindSender
            ? await store.SubmitWithVerifiedSenderAsync(message, SenderId, idempotencyKey, createdAt.AddDays(1), createdAt)
            : await store.SubmitAsync(message, idempotencyKey, createdAt.AddDays(1), createdAt);
        Assert.True(result.IsNew);
        var dispatchId = await fixture.ScalarAsync<Guid>($"SELECT id FROM mailer_outbox WHERE message_id = '{message.Id}';");
        Assert.NotEqual(Guid.Empty, dispatchId);
        return (message.Id, recipient.Id, dispatchId);
    }

    private Dictionary<string, string?> BuildWorkerConfigSettings(string keyRingDir, string appName, bool runOnce) => new(StringComparer.Ordinal)
    {
        ["Mailer:Transport:RuntimeMode"] = "Local",
        ["Mailer:Transport:SmtpHost"] = "127.0.0.1",
        ["Mailer:Transport:SenderAddress"] = "sender@fixture.test",
        ["Mailer:Transport:Recipients"] = "recipient@fixture.invalid",
        ["Mailer:Transport:InstanceId"] = FakeEmailTransport.DefaultTransportInstanceId,
        [LocalOutboundWorkerHost.KeyEnabled] = "true",
        [LocalOutboundWorkerHost.KeyRunOnce] = runOnce ? "true" : "false",
        [LocalOutboundWorkerHost.KeyConnectionString] = fixture.ConnectionString,
        [LocalOutboundWorkerHost.KeyKeyRingDirectory] = keyRingDir,
        [LocalOutboundWorkerHost.KeyApplicationName] = appName,
        [LocalOutboundWorkerHost.KeyTenantId] = Scope.Tenant.Value,
        [LocalOutboundWorkerHost.KeyAppId] = Scope.App.Value,
        [LocalOutboundWorkerHost.KeyStreamId] = Scope.Stream.Value,
        [LocalOutboundWorkerHost.KeySenderId] = SenderId.ToString("D"),
        [LocalOutboundWorkerHost.KeyRouteVersionId] = Route.Value,
        [LocalOutboundWorkerHost.KeyRouteOptionsRef] = "fixture/options",
        [LocalOutboundWorkerHost.KeyFrom] = "sender@fixture.test",
        [LocalOutboundWorkerHost.KeyEnvelopeFrom] = "bounce@fixture.test",
        [LocalOutboundWorkerHost.KeyReplyTo] = "reply@fixture.test",
        [LocalOutboundWorkerHost.KeySubject] = "Fixture subject",
        [LocalOutboundWorkerHost.KeyMessageIdDomain] = "fixture.test",
        [LocalOutboundWorkerHost.KeyTemplateId] = CreateRenderedSnapshot(Scope).Template.Template.TemplateId,
        [LocalOutboundWorkerHost.KeyTemplateVersion] = CreateRenderedSnapshot(Scope).Template.Version.ToString(),
        [LocalOutboundWorkerHost.KeyTemplateContentHash] = CreateRenderedSnapshot(Scope).Template.ContentHash,
        [LocalOutboundWorkerHost.KeyHandoffNamespace] = "handoff/fixture",
        [LocalOutboundWorkerHost.KeyCallbackNamespace] = "callback/fixture",
        [LocalOutboundWorkerHost.KeyPollIntervalMs] = "50",
        [LocalOutboundWorkerHost.KeyLeaseDurationSeconds] = "30",
        [LocalOutboundWorkerHost.KeyRetryExpirySeconds] = "300"
    };

    private Dictionary<string, string?> BuildWorkerEnvSettings(string keyRingDir, string appName, bool runOnce)
    {
        var env = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string?> pair in BuildWorkerConfigSettings(keyRingDir, appName, runOnce))
        {
            env[pair.Key.Replace(":", "__", StringComparison.Ordinal)] = pair.Value;
        }

        return env;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunWorkerProcessAsync(
        IReadOnlyDictionary<string, string?> envSettings)
    {
        string dll = Path.Combine(AppContext.BaseDirectory, "Mailer.Worker.dll");
        Assert.True(File.Exists(dll), $"Missing built host assembly: {dll}");

        var startInfo = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        foreach (KeyValuePair<string, string?> pair in envSettings)
        {
            startInfo.Environment[pair.Key] = pair.Value ?? string.Empty;
        }

        using Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Mailer.Worker process.");
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        bool exited = process.WaitForExit(30_000);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (exited ? process.ExitCode : -1, stdout, stderr);
    }
}
