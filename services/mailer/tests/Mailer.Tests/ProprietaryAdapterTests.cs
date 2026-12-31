using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0241: Focused tests for <see cref="ProprietaryEmailTransport"/> implementing
/// <see cref="IEmailTransport"/> over the in-process proprietary MTA fixtures with
/// scope-bound durable receipts, pre-accept vs post-handoff unknown distinction,
/// zero blind retries, and strict test-assembly isolation.
/// </summary>
public sealed class ProprietaryAdapterTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";
    private const string TransportInstanceId = "proprietary_mta_local_fixture";

    private static Scope CreateScope(
        string tenant = "tenant_local_fixture",
        string app = "app_local_fixture",
        string stream = "transactional") => Scope.Create(
        TenantId.Create(tenant),
        AppId.Create(app),
        StreamId.Create(stream));

    private static TransportSubmission CreateRequest(
        string tenantId = "tenant_local_fixture",
        string recipientAddress = "user@accepted.invalid",
        DateTimeOffset? expiresAt = null,
        byte[]? renderedMime = null) => new()
    {
        TenantId = tenantId,
        MessageId = "message_local_fixture",
        AttemptId = "attempt_local_fixture",
        RouteVersionId = "route_local_v1",
        SenderIdentityId = "sender_local_fixture",
        Recipient = new TransportRecipient
        {
            RecipientId = "recipient_local_fixture",
            Address = recipientAddress
        },
        ContentRef = "content_local_fixture",
        ContentHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        RenderedMime = renderedMime ?? Encoding.UTF8.GetBytes("Subject: proprietary fixture\r\n\r\nfixture body"),
        ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1),
        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [TransportSubmission.TransportMetadataKeys.CorrelationId] = "corr_local_fixture",
            [TransportSubmission.TransportMetadataKeys.TemplateId] = "tmpl_local_fixture"
        }
    };

    [Fact]
    public async Task Accepted_handoff_persists_scope_bound_durable_receipt_and_submits_once()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-accept");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        SubmissionResult result = await adapter.SubmitAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal(1, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.False(string.IsNullOrWhiteSpace(result.TransportReceiptId));
        Assert.Equal("smtp_data_250", result.PhaseEvidence);
        Assert.Null(result.RetryAfter);
        SubmissionResult.Invariants.Validate(result);
        Assert.Equal(1, spool.QueuedCount);

        // Durable receipt can be read back by a fresh adapter instance for the same scope.
        var reloadedAdapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        Assert.True(reloadedAdapter.TryGetDurableReceipt(result.TransportReceiptId!, scope, out ProprietaryScopedReceipt? receipt));
        Assert.NotNull(receipt);
        Assert.Equal(result.TransportReceiptId, receipt!.ReceiptId);
        Assert.Equal("tenant_local_fixture", receipt.TenantId);
        Assert.Equal("app_local_fixture", receipt.AppId);
        Assert.Equal("transactional", receipt.StreamId);
        Assert.Equal("message_local_fixture", receipt.MessageId);
        Assert.Equal("attempt_local_fixture", receipt.AttemptId);
        Assert.Equal("route_local_v1", receipt.RouteVersionId);

        // Cross-scope lookup must fail closed.
        Scope foreignTenantScope = CreateScope(tenant: "tenant_other_fixture");
        Scope foreignAppScope = CreateScope(app: "app_other_fixture");
        Assert.False(reloadedAdapter.TryGetDurableReceipt(result.TransportReceiptId!, foreignTenantScope, out _));
        Assert.False(reloadedAdapter.TryGetDurableReceipt(result.TransportReceiptId!, foreignAppScope, out _));
    }

    [Fact]
    public async Task Pre_accept_spool_rollback_maps_to_transient_without_receipt_or_retry()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-preaccept");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(
            scope,
            spool,
            FixtureSender,
            TransportInstanceId,
            faultSelector: _ => SpoolFaultPoint.BeforeCommitMove);

        SubmissionResult result = await adapter.SubmitAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal(1, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(0, spool.QueuedCount);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Pre_accept_permanent_refusal_maps_to_not_accepted_permanent_without_receipt_or_retry()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-perm");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(
            scope,
            spool,
            FixtureSender,
            TransportInstanceId,
            commitOverride: (_, _, _) => Task.FromResult(
                PrivateSmtpCommitDecision.Reject(550, "5.1.1 synthetic permanent refusal")));

        SubmissionResult result = await adapter.SubmitAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal(1, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.NotAcceptedPermanent, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal(0, spool.QueuedCount);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Post_handoff_drop_after_dot_maps_to_unknown_without_receipt_or_blind_retry()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-unknown");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(
            scope,
            spool,
            FixtureSender,
            TransportInstanceId,
            faultSelector: _ => SpoolFaultPoint.AfterCommitBeforeAck);

        SubmissionResult result = await adapter.SubmitAsync(CreateRequest(), CancellationToken.None);

        Assert.Equal(1, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
        Assert.Equal(TransportInstanceId, result.TransportInstanceId);
        Assert.Null(result.TransportReceiptId);
        Assert.Null(result.RetryAfter);
        Assert.Equal("smtp_commit_pending_unknown", result.PhaseEvidence);
        // Distinguishes post-handoff unknown (committed in spool) from pre-accept rejection.
        Assert.Equal(1, spool.QueuedCount);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Tenant_scope_mismatch_is_policy_blocked_before_handoff()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-scope");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope(tenant: "tenant_expected_fixture");

        var adapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest(tenantId: "tenant_different_fixture"),
            CancellationToken.None);

        Assert.Equal(0, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.PolicyBlocked, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal("pre_accept_scope_guard", result.PhaseEvidence);
        Assert.Equal(0, spool.QueuedCount);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Non_invalid_recipient_is_policy_blocked_without_spooling()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-domain");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        SubmissionResult result = await adapter.SubmitAsync(
            CreateRequest(recipientAddress: "user@example.com"),
            CancellationToken.None);

        Assert.Equal(1, adapter.AttemptCount);
        Assert.Equal(SubmissionOutcome.PolicyBlocked, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal("pre_session_domain_guard", result.PhaseEvidence);
        Assert.Equal(0, spool.QueuedCount);
        SubmissionResult.Invariants.Validate(result);
    }

    [Fact]
    public async Task Expired_submission_fails_validation_before_handoff()
    {
        using var scratch = new FixtureScratchDirectory("mlr0241-expired");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Scope scope = CreateScope();

        var adapter = new ProprietaryEmailTransport(scope, spool, FixtureSender, TransportInstanceId);
        TransportSubmission expired = CreateRequest(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));

        await Assert.ThrowsAsync<ArgumentException>(
            () => adapter.SubmitAsync(expired, CancellationToken.None));

        Assert.Equal(0, adapter.AttemptCount);
        Assert.Equal(0, spool.QueuedCount);
    }

    [Fact]
    public void Adapter_remains_isolated_in_test_assembly_and_out_of_deployable_hosts()
    {
        Assembly testAssembly = typeof(ProprietaryAdapterTests).Assembly;
        Assembly transportAssembly = typeof(ProprietaryEmailTransport).Assembly;

        Assert.Equal(testAssembly, transportAssembly);
        Assert.NotEqual(typeof(IEmailTransport).Assembly, transportAssembly);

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
                t => t.Namespace?.Contains("ProprietaryMta", StringComparison.Ordinal) == true);
        }
    }
}
