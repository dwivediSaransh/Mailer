using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.ProprietaryMta;

/// <summary>
/// Scope-bound durable receipt persisted by <see cref="ProprietaryEmailTransport"/>
/// when an in-process SMTP handoff is accepted with <c>250</c>.
/// </summary>
public sealed record ProprietaryScopedReceipt(
    string ReceiptId,
    string TenantId,
    string AppId,
    string StreamId,
    string MessageId,
    string AttemptId,
    string RouteVersionId,
    string SpoolId,
    DateTimeOffset RecordedAtUtc,
    SubmissionResult Result)
{
    public bool MatchesScope(Scope scope) =>
        string.Equals(TenantId, scope.Tenant.Value, StringComparison.Ordinal) &&
        string.Equals(AppId, scope.App.Value, StringComparison.Ordinal) &&
        string.Equals(StreamId, scope.Stream.Value, StringComparison.Ordinal);
}

/// <summary>
/// In-process proprietary MTA adapter implementing <see cref="IEmailTransport"/> over
/// <see cref="InMemoryDuplexStreamPair"/>, <see cref="PrivateSmtpServerSession"/>,
/// <see cref="PrivateSmtpClientSession"/>, and <see cref="DurableSpool"/>.
/// Kept strictly inside the test assembly with zero network listeners or runtime wiring.
/// Performs at most one submission attempt per <see cref="SubmitAsync"/> call and never
/// blindly retries on <see cref="SubmissionOutcome.Unknown"/> or refusal.
/// </summary>
public sealed class ProprietaryEmailTransport : IEmailTransport
{
    public const string DefaultTransportInstanceId = "proprietary_mta_local_fixture";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false
    };

    private readonly Scope _scope;
    private readonly DurableSpool _spool;
    private readonly string _envelopeSender;
    private readonly string _transportInstanceId;
    private readonly Func<PrivateSmtpEnvelope, SpoolFaultPoint>? _faultSelector;
    private readonly Func<TransportSubmission, PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>>? _commitOverride;
    private readonly TimeSpan _phaseTimeout;
    private readonly string _receiptsDir;
    private int _attemptCount;

    public ProprietaryEmailTransport(
        Scope scope,
        DurableSpool spool,
        string envelopeSender,
        string transportInstanceId = DefaultTransportInstanceId,
        Func<PrivateSmtpEnvelope, SpoolFaultPoint>? faultSelector = null,
        Func<TransportSubmission, PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>>? commitOverride = null,
        TimeSpan? phaseTimeout = null)
    {
        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("A valid non-default Scope is required.", nameof(scope));
        }

        ArgumentNullException.ThrowIfNull(spool);

        if (string.IsNullOrWhiteSpace(envelopeSender))
        {
            throw new ArgumentException("EnvelopeSender is required.", nameof(envelopeSender));
        }

        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        _scope = scope;
        _spool = spool;
        _envelopeSender = envelopeSender.Trim();
        _transportInstanceId = transportInstanceId.Trim();
        _faultSelector = faultSelector;
        _commitOverride = commitOverride;
        _phaseTimeout = phaseTimeout ?? TimeSpan.FromSeconds(5);
        _receiptsDir = Path.Combine(_spool.RootDirectory, "receipts");
        Directory.CreateDirectory(_receiptsDir);
    }

    public int AttemptCount => Volatile.Read(ref _attemptCount);

    public async Task<SubmissionResult> SubmitAsync(
        TransportSubmission request,
        CancellationToken cancellationToken)
    {
        TransportSubmission.Invariants.Validate(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.Equals(request.TenantId, _scope.Tenant.Value, StringComparison.Ordinal))
        {
            return ValidateResult(new SubmissionResult
            {
                Outcome = SubmissionOutcome.PolicyBlocked,
                TransportInstanceId = _transportInstanceId,
                ProviderDiagnostic = "tenant_scope_mismatch",
                PhaseEvidence = "pre_accept_scope_guard"
            });
        }

        Interlocked.Increment(ref _attemptCount);

        await using var pair = new InMemoryDuplexStreamPair();
        Func<PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>> commitHandler =
            _commitOverride is not null
                ? (envelope, ct) => _commitOverride(request, envelope, ct)
                : _spool.CreateSmtpCommitHandler(_faultSelector, simulateCrashWithoutRollback: false);

        var server = new PrivateSmtpServerSession(pair.ServerStream, commitHandler);
        var client = new PrivateSmtpClientSession(pair.ClientStream, _phaseTimeout);

        using var serverCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task serverTask = server.RunAsync(serverCts.Token);

        SubmissionResult rawResult = await client
            .SubmitAsync(request, _envelopeSender, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (client.State is SmtpSessionState.Accepted250
            or SmtpSessionState.Rejected
            or SmtpSessionState.Greeted
            or SmtpSessionState.MailFrom
            or SmtpSessionState.RcptTo
            or SmtpSessionState.Connected)
        {
            try
            {
                await client.QuitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (IOException)
            {
                // Server already closed after terminal decision.
            }
            catch (ObjectDisposedException)
            {
                // Stream already disposed after terminal decision.
            }
        }
        else
        {
            serverCts.Cancel();
        }

        try
        {
            await serverTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Expected when client rejected pre-session or server dropped after DATA.
        }

        await pair.DisposeAsync().ConfigureAwait(false);

        if (rawResult.Outcome == SubmissionOutcome.AcceptedByTransport)
        {
            string spoolId = rawResult.TransportReceiptId!;
            string receiptId = $"pmta_{_scope.Tenant.Value}_{_scope.App.Value}_{_scope.Stream.Value}_{spoolId}";
            SubmissionResult finalResult = ValidateResult(rawResult with
            {
                TransportInstanceId = _transportInstanceId,
                TransportReceiptId = receiptId
            });

            var receipt = new ProprietaryScopedReceipt(
                ReceiptId: receiptId,
                TenantId: _scope.Tenant.Value,
                AppId: _scope.App.Value,
                StreamId: _scope.Stream.Value,
                MessageId: request.MessageId,
                AttemptId: request.AttemptId,
                RouteVersionId: request.RouteVersionId,
                SpoolId: spoolId,
                RecordedAtUtc: DateTimeOffset.UtcNow,
                Result: finalResult);

            await PersistDurableReceiptAsync(receipt, cancellationToken).ConfigureAwait(false);
            return finalResult;
        }

        return ValidateResult(rawResult with
        {
            TransportInstanceId = _transportInstanceId,
            TransportReceiptId = null
        });
    }

    public bool TryGetDurableReceipt(string receiptId, Scope expectedScope, out ProprietaryScopedReceipt? receipt)
    {
        receipt = null;
        if (string.IsNullOrWhiteSpace(receiptId) || expectedScope.Equals(default(Scope)))
        {
            return false;
        }

        string path = GetReceiptPath(receiptId);
        if (!File.Exists(path))
        {
            return false;
        }

        byte[] bytes = File.ReadAllBytes(path);
        ProprietaryScopedReceipt? loaded = JsonSerializer.Deserialize<ProprietaryScopedReceipt>(bytes, SerializerOptions);
        if (loaded is null || !loaded.MatchesScope(expectedScope))
        {
            return false;
        }

        receipt = loaded;
        return true;
    }

    private async Task PersistDurableReceiptAsync(
        ProprietaryScopedReceipt receipt,
        CancellationToken cancellationToken)
    {
        string finalPath = GetReceiptPath(receipt.ReceiptId);
        if (File.Exists(finalPath))
        {
            return;
        }

        string stagingPath = finalPath + ".staging";
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(receipt, SerializerOptions);

        await using (var fs = new FileStream(
            stagingPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            options: FileOptions.WriteThrough))
        {
            await fs.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            fs.Flush(flushToDisk: true);
        }

        File.Move(stagingPath, finalPath, overwrite: false);
    }

    private string GetReceiptPath(string receiptId)
    {
        string keyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(receiptId)));
        return Path.Combine(_receiptsDir, keyHash + ".json");
    }

    private static SubmissionResult ValidateResult(SubmissionResult result)
    {
        SubmissionResult.Invariants.Validate(result);
        return result;
    }
}
