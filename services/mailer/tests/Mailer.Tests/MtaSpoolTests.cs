using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Mailer.Ports;
using Mailer.Tests.Fixtures;
using Mailer.Tests.Fixtures.ProprietaryMta;
using Mailer.Transport.Fake;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0239: focused verification of the isolated durable spool prototype
/// (<see cref="DurableSpool"/>) inside a fixture-owned scratch directory with
/// pre/post-commit rollback/recovery, restart reconciliation, capacity refusal, and zero remote egress.
/// </summary>
public sealed class MtaSpoolTests
{
    private const string FixtureSender = "bounce@mailer-sender.invalid";

    [Fact]
    public async Task BoundedDurableAcceptance_CommitsThroughPrivateSmtp_AndDrainsToFakeTransport()
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-happy");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        await using var pair = new InMemoryDuplexStreamPair();

        var server = new PrivateSmtpServerSession(pair.ServerStream, spool.CreateSmtpCommitHandler());
        var client = new PrivateSmtpClientSession(pair.ClientStream);
        Task serverTask = server.RunAsync();

        TransportSubmission submission = FakeTransportFixture.CreateRequest("user@accepted.invalid") with
        {
            RenderedMime = Encoding.UTF8.GetBytes("Subject: Spool Happy Path\r\n\r\nHello durable spool.")
        };

        SubmissionResult smtpResult = await client.SubmitAsync(submission, FixtureSender);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, smtpResult.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(smtpResult.TransportReceiptId));
        Assert.Equal(1, spool.QueuedCount);
        Assert.True(spool.QueuedBytes > 0);
        Assert.Empty(spool.GetStagingFiles());

        await client.QuitAsync();
        await serverTask;

        // Drain from spool to in-process FakeEmailTransport (no remote egress).
        SpoolEntry? checkedOut = await spool.TryCheckoutNextAsync();
        Assert.NotNull(checkedOut);
        Assert.Equal(1, checkedOut.DeliveryAttempts);
        Assert.Equal("user@accepted.invalid", checkedOut.RcptTo);

        var fakeTransport = new FakeEmailTransport();
        SubmissionResult fakeDelivery = await fakeTransport.SubmitAsync(
            FakeTransportFixture.CreateRequest(checkedOut.RcptTo) with
            {
                RenderedMime = checkedOut.UnstuffedMime
            },
            System.Threading.CancellationToken.None);
        Assert.Equal(SubmissionOutcome.AcceptedByTransport, fakeDelivery.Outcome);

        Assert.True(await spool.AcknowledgeDeliveredAsync(checkedOut.SpoolId));
        Assert.Equal(0, spool.QueuedCount);
        Assert.Equal(0, spool.QueuedBytes);
    }

    [Theory]
    [InlineData(SpoolFaultPoint.BeforeStagingFlush)]
    [InlineData(SpoolFaultPoint.BeforeCommitMove)]
    public async Task FailureBeforeCommit_RollsBackStaging_AndReturnsTransientRejectToSmtpClient(SpoolFaultPoint faultPoint)
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-precommit");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        await using var pair = new InMemoryDuplexStreamPair();

        var server = new PrivateSmtpServerSession(
            pair.ServerStream,
            spool.CreateSmtpCommitHandler(_ => faultPoint, simulateCrashWithoutRollback: false));
        var client = new PrivateSmtpClientSession(pair.ClientStream);
        Task serverTask = server.RunAsync();

        SubmissionResult result = await client.SubmitAsync(
            FakeTransportFixture.CreateRequest("user@accepted.invalid"),
            FixtureSender);

        Assert.Equal(SubmissionOutcome.NotAcceptedTransient, result.Outcome);
        Assert.Null(result.TransportReceiptId);
        Assert.Equal(0, spool.QueuedCount);
        Assert.Equal(0, spool.QueuedBytes);
        Assert.Empty(spool.GetStagingFiles());

        await client.QuitAsync();
        await serverTask;
    }

    [Fact]
    public async Task FailureAfterCommitBeforeAck_PreservesCommittedEntry_AndReconcilesAcrossRestart()
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-postcommit");
        string committedSpoolId;

        using (var initialSpool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath)))
        {
            await using var pair = new InMemoryDuplexStreamPair();
            var server = new PrivateSmtpServerSession(
                pair.ServerStream,
                initialSpool.CreateSmtpCommitHandler(_ => SpoolFaultPoint.AfterCommitBeforeAck));
            var client = new PrivateSmtpClientSession(pair.ClientStream, TimeSpan.FromSeconds(2));
            Task serverTask = server.RunAsync();

            SubmissionResult result = await client.SubmitAsync(
                FakeTransportFixture.CreateRequest("user@ambiguous.invalid"),
                FixtureSender);
            await serverTask;

            // Client sees ambiguous Unknown because 250 OK was lost after durable commit.
            Assert.Equal(SubmissionOutcome.Unknown, result.Outcome);
            Assert.True(client.IsTainted);
            Assert.Equal(1, initialSpool.QueuedCount);

            IReadOnlyList<SpoolEntry> entries = await initialSpool.GetQueuedEntriesAsync();
            committedSpoolId = Assert.Single(entries).SpoolId;
        }

        // Restart spool on the same scratch directory: committed entry must be recovered.
        using var restartedSpool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        Assert.Equal(1, restartedSpool.LastReconciliation.RecoveredCommittedCount);
        Assert.Equal(0, restartedSpool.LastReconciliation.PurgedUncommittedStagingCount);
        Assert.Equal(1, restartedSpool.QueuedCount);

        IReadOnlyList<SpoolEntry> recovered = await restartedSpool.GetQueuedEntriesAsync();
        SpoolEntry entry = Assert.Single(recovered);
        Assert.Equal(committedSpoolId, entry.SpoolId);
        Assert.True(entry.ReconciledAfterRestart);
    }

    [Fact]
    public async Task RestartReconciliation_PurgesOrphanedStaging_ReclaimsInFlight_AndQuarantinesCorrupt()
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-reconcile");
        string deliveredId;
        string inFlightId;
        string corruptId;

        using (var initialSpool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath)))
        {
            // 1. Committed entry that remains queued
            SpoolAcceptResult committed = await initialSpool.AcceptAsync(
                new PrivateSmtpEnvelope("client.invalid", FixtureSender, "one@accepted.invalid", Encoding.UTF8.GetBytes("Subject: 1\r\n\r\nbody1")));
            Assert.Equal(SpoolAcceptStatus.Accepted, committed.Status);
            deliveredId = committed.SpoolId!;

            // 2. Entry checked out for delivery that crashes mid-flight
            SpoolAcceptResult inFlight = await initialSpool.AcceptAsync(
                new PrivateSmtpEnvelope("client.invalid", FixtureSender, "two@accepted.invalid", Encoding.UTF8.GetBytes("Subject: 2\r\n\r\nbody2")));
            Assert.Equal(SpoolAcceptStatus.Accepted, inFlight.Status);
            inFlightId = inFlight.SpoolId!;

            // 3. Entry whose committed file becomes corrupted on disk
            SpoolAcceptResult corrupt = await initialSpool.AcceptAsync(
                new PrivateSmtpEnvelope("client.invalid", FixtureSender, "three@accepted.invalid", Encoding.UTF8.GetBytes("Subject: 3\r\n\r\nbody3")));
            Assert.Equal(SpoolAcceptStatus.Accepted, corrupt.Status);
            corruptId = corrupt.SpoolId!;

            // Check out first entry (deliveredId) and leave it in-flight via simulated delivery crash
            await Assert.ThrowsAsync<IOException>(() => initialSpool.TryCheckoutNextAsync(SpoolFaultPoint.DuringDelivery));
            Assert.Single(initialSpool.GetInFlightFiles());

            // Simulate pre-commit crash leaving orphaned .staging file
            await Assert.ThrowsAsync<IOException>(() => initialSpool.AcceptAsync(
                new PrivateSmtpEnvelope("client.invalid", FixtureSender, "crash@accepted.invalid", Encoding.UTF8.GetBytes("Subject: crash\r\n\r\nbody")),
                SpoolFaultPoint.BeforeCommitMove,
                simulateCrashWithoutRollback: true));
            Assert.Single(initialSpool.GetStagingFiles());

            // Corrupt the third committed file on disk
            string corruptPath = Path.Combine(scratch.FullPath, "committed", $"{corruptId}.committed");
            await File.WriteAllTextAsync(corruptPath, "{corrupt-json");
        }

        using var restarted = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));
        SpoolReconciliationReport report = restarted.LastReconciliation;

        Assert.Equal(1, report.PurgedUncommittedStagingCount);
        Assert.Equal(1, report.ReclaimedInFlightCount);
        Assert.Equal(1, report.RecoveredCommittedCount);
        Assert.Equal(1, report.QuarantinedCorruptCount);
        Assert.Equal(2, report.ActiveQueuedCount);
        Assert.Empty(restarted.GetStagingFiles());
        Assert.Empty(restarted.GetInFlightFiles());
        Assert.Single(restarted.GetQuarantinedFiles());

        IReadOnlyList<SpoolEntry> remaining = await restarted.GetQueuedEntriesAsync();
        Assert.Contains(remaining, e => e.SpoolId == deliveredId && e.DeliveryAttempts == 1 && e.ReconciledAfterRestart);
        Assert.Contains(remaining, e => e.SpoolId == inFlightId && e.DeliveryAttempts == 0 && e.ReconciledAfterRestart);
    }

    [Fact]
    public async Task CapacityRefusal_EnforcesEntryAndByteBounds_AndRecoversCapacityAfterDrain()
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-capacity");
        // Tight bounds: max 2 entries, max 1200 bytes total, max 512 bytes payload.
        using var spool = new DurableSpool(new DurableSpoolOptions(
            scratch.FullPath,
            MaxQueuedEntries: 2,
            MaxTotalBytes: 1200,
            MaxMessageBytes: 512));

        // 1. Oversize single message refused
        SpoolAcceptResult tooBig = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "user@accepted.invalid", new byte[513]));
        Assert.Equal(SpoolAcceptStatus.RefusedMessageTooLarge, tooBig.Status);
        Assert.Equal(0, spool.QueuedCount);

        // 2. Two small messages accepted
        SpoolAcceptResult first = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "a@accepted.invalid", Encoding.UTF8.GetBytes("Subject: A\r\n\r\na")));
        SpoolAcceptResult second = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "b@accepted.invalid", Encoding.UTF8.GetBytes("Subject: B\r\n\r\nb")));
        Assert.Equal(SpoolAcceptStatus.Accepted, first.Status);
        Assert.Equal(SpoolAcceptStatus.Accepted, second.Status);
        Assert.Equal(2, spool.QueuedCount);

        // 3. Third message refused by entry count bound
        SpoolAcceptResult thirdRefused = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "c@accepted.invalid", Encoding.UTF8.GetBytes("Subject: C\r\n\r\nc")));
        Assert.Equal(SpoolAcceptStatus.RefusedCapacityEntries, thirdRefused.Status);
        Assert.Equal(2, spool.QueuedCount);

        // 4. Drain one entry to free capacity, then verify byte-limit refusal with a larger payload
        SpoolEntry? drained = await spool.TryCheckoutNextAsync();
        Assert.NotNull(drained);
        Assert.True(await spool.AcknowledgeDeliveredAsync(drained.SpoolId));
        Assert.Equal(1, spool.QueuedCount);

        SpoolAcceptResult byteRefused = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "d@accepted.invalid", new byte[500]));
        Assert.Equal(SpoolAcceptStatus.RefusedCapacityBytes, byteRefused.Status);
        Assert.Equal(1, spool.QueuedCount);

        // 5. Small message fits within remaining byte capacity
        SpoolAcceptResult smallAccepted = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "e@accepted.invalid", Encoding.UTF8.GetBytes("Subject: E\r\n\r\ne")));
        Assert.Equal(SpoolAcceptStatus.Accepted, smallAccepted.Status);
        Assert.Equal(2, spool.QueuedCount);
    }

    [Fact]
    public async Task SpoolRefusesRoutableExternalDomains_WithZeroRemoteEgress()
    {
        using var scratch = new FixtureScratchDirectory("mlr0239-egress");
        using var spool = new DurableSpool(new DurableSpoolOptions(scratch.FullPath));

        SpoolAcceptResult refused = await spool.AcceptAsync(
            new PrivateSmtpEnvelope("client.invalid", FixtureSender, "user@example.com", Encoding.UTF8.GetBytes("Subject: External\r\n\r\nblocked")));
        Assert.Equal(SpoolAcceptStatus.RefusedInvalidEnvelope, refused.Status);
        Assert.Equal(0, spool.QueuedCount);
        Assert.Empty(spool.GetStagingFiles());
    }
}
