using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Tests.Fixtures.ProprietaryMta;

/// <summary>
/// Bounded configuration for the MLR-0239 isolated durable spool prototype.
/// Operates exclusively inside a fixture-owned scratch directory with zero network or runtime wiring.
/// </summary>
public sealed record DurableSpoolOptions(
    string RootDirectory,
    int MaxQueuedEntries = 16,
    long MaxTotalBytes = 2 * 1024 * 1024,
    int MaxMessageBytes = PrivateSmtpLimits.MaxDataBytes,
    bool FlushToDisk = true);

/// <summary>
/// Deterministic fault-injection points for proving pre-commit rollback, post-commit recovery,
/// and delivery-crash reconciliation.
/// </summary>
public enum SpoolFaultPoint
{
    None,
    BeforeStagingFlush,
    BeforeCommitMove,
    AfterCommitBeforeAck,
    DuringDelivery
}

/// <summary>
/// Outcome of attempting to durably accept an envelope into <see cref="DurableSpool"/>.
/// </summary>
public enum SpoolAcceptStatus
{
    Accepted,
    RefusedCapacityEntries,
    RefusedCapacityBytes,
    RefusedMessageTooLarge,
    RefusedInvalidEnvelope,
    FailedBeforeCommit,
    FailedAfterCommit
}

/// <summary>
/// Result returned by <see cref="DurableSpool.AcceptAsync"/>.
/// </summary>
public sealed record SpoolAcceptResult(
    SpoolAcceptStatus Status,
    string? SpoolId,
    string Reason)
{
    public bool IsCommitted => Status is SpoolAcceptStatus.Accepted or SpoolAcceptStatus.FailedAfterCommit;
}

/// <summary>
/// Immutable in-memory projection of a durably spooled message.
/// </summary>
public sealed record SpoolEntry(
    string SpoolId,
    string HeloDomain,
    string MailFrom,
    string RcptTo,
    string PayloadSha256,
    int PayloadBytes,
    long StoredBytes,
    DateTimeOffset AcceptedAtUtc,
    int DeliveryAttempts,
    bool ReconciledAfterRestart,
    byte[] UnstuffedMime);

/// <summary>
/// Summary of actions taken when <see cref="DurableSpool"/> opens and reconciles its scratch directory.
/// </summary>
public sealed record SpoolReconciliationReport(
    int PurgedUncommittedStagingCount,
    int RecoveredCommittedCount,
    int ReclaimedInFlightCount,
    int QuarantinedCorruptCount,
    int ActiveQueuedCount,
    long ActiveQueuedBytes);

/// <summary>
/// Fixture-owned temporary scratch directory that is created per test and deleted on disposal.
/// </summary>
public sealed class FixtureScratchDirectory : IDisposable
{
    public string FullPath { get; }

    public FixtureScratchDirectory(string? prefix = null)
    {
        string safePrefix = string.IsNullOrWhiteSpace(prefix) ? "mailer-spool" : prefix.Trim();
        FullPath = Path.Combine(Path.GetTempPath(), $"{safePrefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(FullPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(FullPath))
        {
            Directory.Delete(FullPath, recursive: true);
        }
    }
}

/// <summary>
/// Isolated durable spool prototype for MLR-0239.
/// Implements a bounded two-phase staging-to-committed acceptance point, pre/post-commit fault
/// handling, restart reconciliation, capacity refusal, and zero remote egress.
/// </summary>
public sealed class DurableSpool : IDisposable
{
    private const string StagingExtension = ".staging";
    private const string CommittedExtension = ".committed";
    private const string InFlightExtension = ".inflight";
    private const string QuarantineExtension = ".quarantine";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false
    };

    private readonly DurableSpoolOptions _options;
    private readonly string _incomingDir;
    private readonly string _committedDir;
    private readonly string _inFlightDir;
    private readonly string _quarantineDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, SpoolEntry> _entries = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _disposed;

    public string RootDirectory { get; }

    public int QueuedCount { get; private set; }

    public long QueuedBytes { get; private set; }

    public SpoolReconciliationReport LastReconciliation { get; private set; }

    public DurableSpool(DurableSpoolOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootDirectory) || !Path.IsPathRooted(options.RootDirectory))
        {
            throw new ArgumentException("RootDirectory must be a rooted fixture scratch path.", nameof(options));
        }

        if (options.MaxQueuedEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxQueuedEntries must be positive.");
        }

        if (options.MaxTotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxTotalBytes must be positive.");
        }

        if (options.MaxMessageBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxMessageBytes must be positive.");
        }

        _options = options;
        RootDirectory = Path.GetFullPath(options.RootDirectory);
        _incomingDir = Path.Combine(RootDirectory, "incoming");
        _committedDir = Path.Combine(RootDirectory, "committed");
        _inFlightDir = Path.Combine(RootDirectory, "inflight");
        _quarantineDir = Path.Combine(RootDirectory, "quarantine");

        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(_incomingDir);
        Directory.CreateDirectory(_committedDir);
        Directory.CreateDirectory(_inFlightDir);
        Directory.CreateDirectory(_quarantineDir);

        LastReconciliation = ReconcileOnStartup();
    }

    /// <summary>
    /// Creates an SMTP commit handler for <see cref="PrivateSmtpServerSession"/> so the protocol
    /// prototype can persist envelopes to this durable spool without any runtime wiring.
    /// </summary>
    public Func<PrivateSmtpEnvelope, CancellationToken, Task<PrivateSmtpCommitDecision>> CreateSmtpCommitHandler(
        Func<PrivateSmtpEnvelope, SpoolFaultPoint>? faultSelector = null,
        bool simulateCrashWithoutRollback = false)
    {
        return async (envelope, ct) =>
        {
            SpoolFaultPoint fault = faultSelector?.Invoke(envelope) ?? SpoolFaultPoint.None;
            try
            {
                SpoolAcceptResult result = await AcceptAsync(
                    envelope,
                    fault,
                    simulateCrashWithoutRollback,
                    ct).ConfigureAwait(false);

                return result.Status switch
                {
                    SpoolAcceptStatus.Accepted => PrivateSmtpCommitDecision.Accept(result.SpoolId!),
                    SpoolAcceptStatus.RefusedCapacityEntries or SpoolAcceptStatus.RefusedCapacityBytes
                        => PrivateSmtpCommitDecision.Reject(452, $"4.3.1 {result.Reason}"),
                    SpoolAcceptStatus.RefusedMessageTooLarge
                        => PrivateSmtpCommitDecision.Reject(552, $"5.3.4 {result.Reason}"),
                    SpoolAcceptStatus.RefusedInvalidEnvelope
                        => PrivateSmtpCommitDecision.Reject(553, $"5.1.3 {result.Reason}"),
                    SpoolAcceptStatus.FailedBeforeCommit
                        => PrivateSmtpCommitDecision.Reject(451, $"4.3.0 {result.Reason}"),
                    SpoolAcceptStatus.FailedAfterCommit
                        => PrivateSmtpCommitDecision.DropAfterDot(),
                    _ => PrivateSmtpCommitDecision.Reject(451, "4.3.0 Unknown spool failure")
                };
            }
            catch (IOException)
            {
                return PrivateSmtpCommitDecision.Reject(451, "4.3.0 Simulated pre-commit spool crash");
            }
        };
    }

    /// <summary>
    /// Attempts to stage, flush, and atomically commit an envelope into the durable spool.
    /// </summary>
    public async Task<SpoolAcceptResult> AcceptAsync(
        PrivateSmtpEnvelope envelope,
        SpoolFaultPoint fault = SpoolFaultPoint.None,
        bool simulateCrashWithoutRollback = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(envelope);

        if (!PrivateSmtpLimits.IsValidFixtureMailbox(envelope.MailFrom, requireInvalidTld: true, out string normalizedFrom) ||
            !PrivateSmtpLimits.IsValidFixtureMailbox(envelope.RcptTo, requireInvalidTld: true, out string normalizedTo))
        {
            return new SpoolAcceptResult(
                SpoolAcceptStatus.RefusedInvalidEnvelope,
                null,
                "Envelope addresses must be valid non-routable .invalid fixture mailboxes.");
        }

        if (envelope.UnstuffedMime.Length > _options.MaxMessageBytes)
        {
            return new SpoolAcceptResult(
                SpoolAcceptStatus.RefusedMessageTooLarge,
                null,
                $"Message payload {envelope.UnstuffedMime.Length} exceeds limit {_options.MaxMessageBytes}.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (QueuedCount + 1 > _options.MaxQueuedEntries)
            {
                return new SpoolAcceptResult(
                    SpoolAcceptStatus.RefusedCapacityEntries,
                    null,
                    $"Spool entry limit {_options.MaxQueuedEntries} reached.");
            }

            string spoolId = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Interlocked.Increment(ref _sequence):D6}-{Guid.NewGuid():N}"[..36];
            string payloadSha = Convert.ToHexStringLower(SHA256.HashData(envelope.UnstuffedMime));
            var record = new SpoolDiskRecord(
                SpoolId: spoolId,
                HeloDomain: envelope.HeloDomain,
                MailFrom: normalizedFrom,
                RcptTo: normalizedTo,
                PayloadSha256: payloadSha,
                PayloadBytes: envelope.UnstuffedMime.Length,
                AcceptedAtUtc: DateTimeOffset.UtcNow,
                DeliveryAttempts: 0,
                PayloadBase64: Convert.ToBase64String(envelope.UnstuffedMime));

            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(record, SerializerOptions);

            if (QueuedBytes + serialized.Length > _options.MaxTotalBytes)
            {
                return new SpoolAcceptResult(
                    SpoolAcceptStatus.RefusedCapacityBytes,
                    null,
                    $"Spool byte capacity {_options.MaxTotalBytes} exceeded.");
            }

            string stagingPath = GetScopedPath(_incomingDir, spoolId + StagingExtension);
            string committedPath = GetScopedPath(_committedDir, spoolId + CommittedExtension);

            try
            {
                await using (var fs = new FileStream(
                    stagingPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    options: _options.FlushToDisk ? FileOptions.WriteThrough : FileOptions.None))
                {
                    if (fault == SpoolFaultPoint.BeforeStagingFlush)
                    {
                        int partialLength = Math.Min(16, serialized.Length);
                        await fs.WriteAsync(serialized.AsMemory(0, partialLength), cancellationToken).ConfigureAwait(false);
                        if (simulateCrashWithoutRollback)
                        {
                            throw new IOException("Injected crash before staging flush.");
                        }

                        await fs.DisposeAsync().ConfigureAwait(false);
                        TryDeleteFile(stagingPath);
                        return new SpoolAcceptResult(
                            SpoolAcceptStatus.FailedBeforeCommit,
                            null,
                            "Pre-commit failure before staging flush; rolled back.");
                    }

                    await fs.WriteAsync(serialized, cancellationToken).ConfigureAwait(false);
                    fs.Flush(flushToDisk: _options.FlushToDisk);
                }

                if (fault == SpoolFaultPoint.BeforeCommitMove)
                {
                    if (simulateCrashWithoutRollback)
                    {
                        throw new IOException("Injected crash before atomic commit move.");
                    }

                    TryDeleteFile(stagingPath);
                    return new SpoolAcceptResult(
                        SpoolAcceptStatus.FailedBeforeCommit,
                        null,
                        "Pre-commit failure before atomic commit; rolled back.");
                }

                // Durable acceptance point: atomic rename from incoming/ to committed/.
                File.Move(stagingPath, committedPath, overwrite: false);
            }
            catch (IOException) when (simulateCrashWithoutRollback)
            {
                // Leave uncommitted staging file on disk so restart reconciliation proves cleanup.
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDeleteFile(stagingPath);
                return new SpoolAcceptResult(
                    SpoolAcceptStatus.FailedBeforeCommit,
                    null,
                    $"Pre-commit failure rolled back: {ex.Message}");
            }

            var entry = ToSpoolEntry(record, serialized.Length, reconciledAfterRestart: false);
            _entries[spoolId] = entry;
            QueuedCount++;
            QueuedBytes += serialized.Length;

            if (fault == SpoolFaultPoint.AfterCommitBeforeAck)
            {
                return new SpoolAcceptResult(
                    SpoolAcceptStatus.FailedAfterCommit,
                    spoolId,
                    "Post-commit failure before caller acknowledgement; entry remains durably committed.");
            }

            return new SpoolAcceptResult(
                SpoolAcceptStatus.Accepted,
                spoolId,
                "Durably committed to spool.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Checks out the oldest committed entry into <c>inflight/</c> for fake local delivery.
    /// </summary>
    public async Task<SpoolEntry?> TryCheckoutNextAsync(
        SpoolFaultPoint fault = SpoolFaultPoint.None,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SpoolEntry? next = _entries.Values
                .OrderBy(e => e.AcceptedAtUtc)
                .ThenBy(e => e.SpoolId, StringComparer.Ordinal)
                .FirstOrDefault(e => File.Exists(GetScopedPath(_committedDir, e.SpoolId + CommittedExtension)));

            if (next is null)
            {
                return null;
            }

            string committedPath = GetScopedPath(_committedDir, next.SpoolId + CommittedExtension);
            string inFlightPath = GetScopedPath(_inFlightDir, next.SpoolId + InFlightExtension);

            SpoolDiskRecord existing = ReadRecord(committedPath);
            SpoolDiskRecord updatedRecord = existing with { DeliveryAttempts = existing.DeliveryAttempts + 1 };
            byte[] updatedBytes = JsonSerializer.SerializeToUtf8Bytes(updatedRecord, SerializerOptions);

            long previousStoredBytes = next.StoredBytes;
            File.Move(committedPath, inFlightPath, overwrite: false);
            await File.WriteAllBytesAsync(inFlightPath, updatedBytes, cancellationToken).ConfigureAwait(false);

            SpoolEntry updatedEntry = ToSpoolEntry(updatedRecord, updatedBytes.Length, next.ReconciledAfterRestart);
            _entries[next.SpoolId] = updatedEntry;
            QueuedBytes += updatedBytes.Length - previousStoredBytes;

            if (fault == SpoolFaultPoint.DuringDelivery)
            {
                throw new IOException($"Injected delivery crash while {next.SpoolId} was in-flight.");
            }

            return updatedEntry;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Completes delivery for an in-flight (or committed) entry, freeing its spool capacity.
    /// </summary>
    public async Task<bool> AcknowledgeDeliveredAsync(string spoolId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(spoolId))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_entries.Remove(spoolId, out SpoolEntry? entry))
            {
                return false;
            }

            TryDeleteFile(GetScopedPath(_inFlightDir, spoolId + InFlightExtension));
            TryDeleteFile(GetScopedPath(_committedDir, spoolId + CommittedExtension));
            QueuedCount = Math.Max(0, QueuedCount - 1);
            QueuedBytes = Math.Max(0, QueuedBytes - entry.StoredBytes);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Returns a snapshot of all currently queued entries (committed or in-flight).
    /// </summary>
    public async Task<IReadOnlyList<SpoolEntry>> GetQueuedEntriesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _entries.Values
                .OrderBy(e => e.AcceptedAtUtc)
                .ThenBy(e => e.SpoolId, StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<string> GetQuarantinedFiles() =>
        Directory.GetFiles(_quarantineDir).Select(Path.GetFileName).OfType<string>().OrderBy(x => x, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> GetStagingFiles() =>
        Directory.GetFiles(_incomingDir).Select(Path.GetFileName).OfType<string>().OrderBy(x => x, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<string> GetInFlightFiles() =>
        Directory.GetFiles(_inFlightDir).Select(Path.GetFileName).OfType<string>().OrderBy(x => x, StringComparer.Ordinal).ToArray();

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _gate.Dispose();
        }
    }

    private SpoolReconciliationReport ReconcileOnStartup()
    {
        _entries.Clear();
        QueuedCount = 0;
        QueuedBytes = 0;

        int purgedStaging = 0;
        int recoveredCommitted = 0;
        int reclaimedInFlight = 0;
        int quarantined = 0;

        // 1. Roll back any uncommitted staging files left by a pre-commit crash.
        foreach (string stagingFile in Directory.GetFiles(_incomingDir))
        {
            TryDeleteFile(stagingFile);
            purgedStaging++;
        }

        // 2. Reclaim any in-flight entries back to committed/ so crashes during delivery do not drop mail.
        foreach (string inFlightFile in Directory.GetFiles(_inFlightDir))
        {
            if (TryLoadAndVerify(inFlightFile, out SpoolDiskRecord? record, out long byteLength))
            {
                string targetPath = GetScopedPath(_committedDir, record!.SpoolId + CommittedExtension);
                if (!File.Exists(targetPath))
                {
                    File.Move(inFlightFile, targetPath, overwrite: false);
                }
                else
                {
                    TryDeleteFile(inFlightFile);
                }

                _entries[record.SpoolId] = ToSpoolEntry(record, byteLength, reconciledAfterRestart: true);
                reclaimedInFlight++;
            }
            else
            {
                QuarantineFile(inFlightFile);
                quarantined++;
            }
        }

        // 3. Reload all valid committed entries and quarantine any corrupted records.
        foreach (string committedFile in Directory.GetFiles(_committedDir))
        {
            if (TryLoadAndVerify(committedFile, out SpoolDiskRecord? record, out long byteLength))
            {
                if (!_entries.ContainsKey(record!.SpoolId))
                {
                    _entries[record.SpoolId] = ToSpoolEntry(record, byteLength, reconciledAfterRestart: true);
                    recoveredCommitted++;
                }
            }
            else
            {
                QuarantineFile(committedFile);
                quarantined++;
            }
        }

        QueuedCount = _entries.Count;
        QueuedBytes = _entries.Values.Sum(e => e.StoredBytes);

        return new SpoolReconciliationReport(
            PurgedUncommittedStagingCount: purgedStaging,
            RecoveredCommittedCount: recoveredCommitted,
            ReclaimedInFlightCount: reclaimedInFlight,
            QuarantinedCorruptCount: quarantined,
            ActiveQueuedCount: QueuedCount,
            ActiveQueuedBytes: QueuedBytes);
    }

    private void QuarantineFile(string sourcePath)
    {
        string name = Path.GetFileName(sourcePath);
        string targetPath = GetScopedPath(_quarantineDir, $"{name}.{Guid.NewGuid():N}{QuarantineExtension}");
        File.Move(sourcePath, targetPath, overwrite: false);
    }

    private static bool TryLoadAndVerify(string path, out SpoolDiskRecord? record, out long byteLength)
    {
        record = null;
        byteLength = 0;
        try
        {
            byte[] raw = File.ReadAllBytes(path);
            byteLength = raw.LongLength;
            SpoolDiskRecord? parsed = JsonSerializer.Deserialize<SpoolDiskRecord>(raw, SerializerOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.SpoolId))
            {
                return false;
            }

            byte[] payload = Convert.FromBase64String(parsed.PayloadBase64);
            if (payload.Length != parsed.PayloadBytes)
            {
                return false;
            }

            string actualSha = Convert.ToHexStringLower(SHA256.HashData(payload));
            if (!string.Equals(actualSha, parsed.PayloadSha256, StringComparison.Ordinal))
            {
                return false;
            }

            record = parsed;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static SpoolDiskRecord ReadRecord(string path)
    {
        byte[] raw = File.ReadAllBytes(path);
        return JsonSerializer.Deserialize<SpoolDiskRecord>(raw, SerializerOptions)
            ?? throw new InvalidDataException($"Unable to deserialize spool record at {path}.");
    }

    private static SpoolEntry ToSpoolEntry(SpoolDiskRecord record, long storedBytes, bool reconciledAfterRestart)
    {
        byte[] payload = Convert.FromBase64String(record.PayloadBase64);
        return new SpoolEntry(
            SpoolId: record.SpoolId,
            HeloDomain: record.HeloDomain,
            MailFrom: record.MailFrom,
            RcptTo: record.RcptTo,
            PayloadSha256: record.PayloadSha256,
            PayloadBytes: record.PayloadBytes,
            StoredBytes: storedBytes,
            AcceptedAtUtc: record.AcceptedAtUtc,
            DeliveryAttempts: record.DeliveryAttempts,
            ReconciledAfterRestart: reconciledAfterRestart,
            UnstuffedMime: payload);
    }

    private static string GetScopedPath(string directory, string fileName)
    {
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0)
        {
            throw new ArgumentException("Invalid spool filename.", nameof(fileName));
        }

        return Path.Combine(directory, fileName);
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed record SpoolDiskRecord(
        string SpoolId,
        string HeloDomain,
        string MailFrom,
        string RcptTo,
        string PayloadSha256,
        int PayloadBytes,
        DateTimeOffset AcceptedAtUtc,
        int DeliveryAttempts,
        string PayloadBase64);
}
