using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.ProprietaryMta;

/// <summary>
/// Bounded configuration for the MLR-0240 local retry and destination-cap scheduler prototype.
/// Operates exclusively in-process over <see cref="DurableSpool"/> and <see cref="IEmailTransport"/>
/// using an injected <see cref="TimeProvider"/>.
/// </summary>
public sealed record DeliverySchedulerOptions(
    int MaxConcurrencyPerDestination = 2,
    int MaxGlobalConcurrency = 8,
    int MaxAttempts = 4,
    TimeSpan? BaseRetryDelay = null,
    TimeSpan? MaxRetryDelay = null,
    TimeSpan? DefaultMessageTtl = null,
    int MaxHops = 5,
    string LocalMtaIdentity = "mta-local-fixture.invalid")
{
    public TimeSpan EffectiveBaseRetryDelay => BaseRetryDelay ?? TimeSpan.FromSeconds(10);
    public TimeSpan EffectiveMaxRetryDelay => MaxRetryDelay ?? TimeSpan.FromMinutes(5);
    public TimeSpan EffectiveDefaultTtl => DefaultMessageTtl ?? TimeSpan.FromHours(1);
}

/// <summary>
/// Terminal or active scheduling state for a spooled message.
/// </summary>
public enum ScheduledDeliveryState
{
    Pending,
    RetryScheduled,
    Delivered,
    Expired,
    FailedPermanent,
    PolicyBlocked,
    LoopDetected,
    DuplicateSuppressed
}

/// <summary>
/// Durable scheduling metadata persisted per message so restarts preserve retry counts,
/// backoff deadlines, expiry timestamps, and terminal/idempotency records.
/// </summary>
public sealed record ScheduledDeliveryRecord(
    string SpoolId,
    string MessageId,
    string DestinationDomain,
    string RcptTo,
    ScheduledDeliveryState State,
    int AttemptCount,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    DateTimeOffset NextAttemptAtUtc,
    string? LastOutcome,
    string? LastDiagnostic,
    string? TransportReceiptId);

/// <summary>
/// Summary of a single scheduler pump/dispatch pass.
/// </summary>
public sealed record SchedulerPumpReport(
    int DispatchedCount,
    int DeliveredCount,
    int RetryScheduledCount,
    int ExpiredCount,
    int TerminalFailedCount,
    int LoopRejectedCount,
    int DuplicateSuppressedCount,
    int DeferredByDestinationCapCount);

/// <summary>
/// Deterministic <see cref="TimeProvider"/> for test control without wall-clock delays.
/// </summary>
public sealed class DeterministicSchedulerClock : TimeProvider
{
    private DateTimeOffset _utcNow;

    public DeterministicSchedulerClock(DateTimeOffset initialUtcNow)
    {
        _utcNow = initialUtcNow.ToUniversalTime();
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delta), "Deterministic clock cannot move backwards.");
        }

        _utcNow = _utcNow.Add(delta);
    }

    public void SetUtcNow(DateTimeOffset utcNow)
    {
        _utcNow = utcNow.ToUniversalTime();
    }
}

/// <summary>
/// Isolated local retry and destination-cap scheduler prototype for MLR-0240.
/// Coordinates <see cref="DurableSpool"/> persistence, per-destination concurrency caps,
/// deterministic retry/backoff and TTL expiry, restart/replay idempotency, and loop prevention.
/// </summary>
public sealed class DeliveryScheduler : IDisposable
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false
    };

    private readonly DurableSpool _spool;
    private readonly IEmailTransport _transport;
    private readonly TimeProvider _clock;
    private readonly DeliverySchedulerOptions _options;
    private readonly string _stateDir;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly Dictionary<string, ScheduledDeliveryRecord> _records = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _messageIdToSpoolId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activeByDestination = new(StringComparer.OrdinalIgnoreCase);
    private int _activeGlobal;
    private bool _disposed;

    public DeliveryScheduler(
        DurableSpool spool,
        IEmailTransport transport,
        TimeProvider clock,
        DeliverySchedulerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(spool);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(clock);

        _options = options ?? new DeliverySchedulerOptions();
        if (_options.MaxConcurrencyPerDestination <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrencyPerDestination must be positive.");
        }

        if (_options.MaxGlobalConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxGlobalConcurrency must be positive.");
        }

        if (_options.MaxAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxAttempts must be positive.");
        }

        if (_options.MaxHops <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxHops must be positive.");
        }

        _spool = spool;
        _transport = transport;
        _clock = clock;
        _stateDir = Path.Combine(_spool.RootDirectory, "scheduler-state");
        Directory.CreateDirectory(_stateDir);

        LoadPersistedStateAndReconcileSpool();
    }

    /// <summary>
    /// Enqueues an envelope into the durable spool and registers its scheduling metadata.
    /// Rejects duplicate <paramref name="messageId"/> submissions without upstream retry/re-send.
    /// </summary>
    public async Task<ScheduledDeliveryRecord> EnqueueAsync(
        PrivateSmtpEnvelope envelope,
        string messageId,
        DateTimeOffset? expiresAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(envelope);
        if (string.IsNullOrWhiteSpace(messageId))
        {
            throw new ArgumentException("MessageId is required.", nameof(messageId));
        }

        DateTimeOffset now = _clock.GetUtcNow();
        DateTimeOffset effectiveExpiry = (expiresAtUtc ?? now.Add(_options.EffectiveDefaultTtl)).ToUniversalTime();

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_messageIdToSpoolId.TryGetValue(messageId, out string? existingSpoolId) &&
                _records.TryGetValue(existingSpoolId, out ScheduledDeliveryRecord? existingRecord))
            {
                return existingRecord with { State = ScheduledDeliveryState.DuplicateSuppressed };
            }

            if (DetectLoop(envelope.UnstuffedMime, out string loopReason))
            {
                string loopSpoolId = $"loop-{Guid.NewGuid():N}"[..36];
                var loopRecord = new ScheduledDeliveryRecord(
                    SpoolId: loopSpoolId,
                    MessageId: messageId,
                    DestinationDomain: ExtractDomain(envelope.RcptTo),
                    RcptTo: envelope.RcptTo,
                    State: ScheduledDeliveryState.LoopDetected,
                    AttemptCount: 0,
                    CreatedAtUtc: now,
                    ExpiresAtUtc: effectiveExpiry,
                    NextAttemptAtUtc: DateTimeOffset.MaxValue,
                    LastOutcome: "LoopDetected",
                    LastDiagnostic: loopReason,
                    TransportReceiptId: null);

                PersistRecord(loopRecord);
                _records[loopSpoolId] = loopRecord;
                _messageIdToSpoolId[messageId] = loopSpoolId;
                return loopRecord;
            }

            SpoolAcceptResult accept = await _spool.AcceptAsync(envelope, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!accept.IsCommitted || string.IsNullOrWhiteSpace(accept.SpoolId))
            {
                throw new InvalidOperationException($"DurableSpool refused envelope: {accept.Status} ({accept.Reason})");
            }

            var record = new ScheduledDeliveryRecord(
                SpoolId: accept.SpoolId,
                MessageId: messageId,
                DestinationDomain: ExtractDomain(envelope.RcptTo),
                RcptTo: envelope.RcptTo,
                State: ScheduledDeliveryState.Pending,
                AttemptCount: 0,
                CreatedAtUtc: now,
                ExpiresAtUtc: effectiveExpiry,
                NextAttemptAtUtc: now,
                LastOutcome: null,
                LastDiagnostic: null,
                TransportReceiptId: null);

            PersistRecord(record);
            _records[record.SpoolId] = record;
            _messageIdToSpoolId[messageId] = record.SpoolId;
            return record;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <summary>
    /// Runs one deterministic dispatch pass up to destination and global concurrency caps.
    /// </summary>
    public async Task<SchedulerPumpReport> PumpOnceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        DateTimeOffset now = _clock.GetUtcNow();
        IReadOnlyList<SpoolEntry> spooled = await _spool.GetQueuedEntriesAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<string, SpoolEntry> spoolById = spooled.ToDictionary(e => e.SpoolId, StringComparer.Ordinal);

        int expiredCount = 0;
        int loopRejectedCount = 0;
        int deferredByCap = 0;
        int duplicateSuppressed = 0;

        var dispatchQueue = new List<(ScheduledDeliveryRecord Record, SpoolEntry Entry)>();

        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Ensure any entry reconciled directly into DurableSpool (e.g. after crash/restart)
            // has a scheduler record before dispatching.
            foreach (SpoolEntry entry in spooled)
            {
                if (!_records.ContainsKey(entry.SpoolId))
                {
                    var recovered = new ScheduledDeliveryRecord(
                        SpoolId: entry.SpoolId,
                        MessageId: $"recovered-{entry.SpoolId}",
                        DestinationDomain: ExtractDomain(entry.RcptTo),
                        RcptTo: entry.RcptTo,
                        State: entry.DeliveryAttempts > 0 ? ScheduledDeliveryState.RetryScheduled : ScheduledDeliveryState.Pending,
                        AttemptCount: entry.DeliveryAttempts,
                        CreatedAtUtc: entry.AcceptedAtUtc,
                        ExpiresAtUtc: entry.AcceptedAtUtc.Add(_options.EffectiveDefaultTtl),
                        NextAttemptAtUtc: now,
                        LastOutcome: entry.ReconciledAfterRestart ? "ReconciledAfterRestart" : null,
                        LastDiagnostic: null,
                        TransportReceiptId: null);

                    PersistRecord(recovered);
                    _records[recovered.SpoolId] = recovered;
                    _messageIdToSpoolId.TryAdd(recovered.MessageId, recovered.SpoolId);
                }
            }

            List<ScheduledDeliveryRecord> candidates = _records.Values
                .Where(r => r.State is ScheduledDeliveryState.Pending or ScheduledDeliveryState.RetryScheduled)
                .OrderBy(r => r.NextAttemptAtUtc)
                .ThenBy(r => r.CreatedAtUtc)
                .ThenBy(r => r.SpoolId, StringComparer.Ordinal)
                .ToList();

            foreach (ScheduledDeliveryRecord candidate in candidates)
            {
                if (!spoolById.TryGetValue(candidate.SpoolId, out SpoolEntry? entry))
                {
                    // Already drained from spool; mark duplicate-suppressed/delivered if not terminal.
                    duplicateSuppressed++;
                    continue;
                }

                if (now >= candidate.ExpiresAtUtc)
                {
                    ScheduledDeliveryRecord expired = candidate with
                    {
                        State = ScheduledDeliveryState.Expired,
                        LastOutcome = "Expired",
                        LastDiagnostic = $"Message expired at {candidate.ExpiresAtUtc:O} before attempt at {now:O}."
                    };
                    PersistRecord(expired);
                    _records[expired.SpoolId] = expired;
                    await _spool.AcknowledgeDeliveredAsync(expired.SpoolId, cancellationToken).ConfigureAwait(false);
                    expiredCount++;
                    continue;
                }

                if (DetectLoop(entry.UnstuffedMime, out string loopReason))
                {
                    ScheduledDeliveryRecord looped = candidate with
                    {
                        State = ScheduledDeliveryState.LoopDetected,
                        LastOutcome = "LoopDetected",
                        LastDiagnostic = loopReason
                    };
                    PersistRecord(looped);
                    _records[looped.SpoolId] = looped;
                    await _spool.AcknowledgeDeliveredAsync(looped.SpoolId, cancellationToken).ConfigureAwait(false);
                    loopRejectedCount++;
                    continue;
                }

                if (candidate.NextAttemptAtUtc > now)
                {
                    continue;
                }

                if (_activeGlobal >= _options.MaxGlobalConcurrency)
                {
                    deferredByCap++;
                    continue;
                }

                int destActive = _activeByDestination.GetValueOrDefault(candidate.DestinationDomain, 0);
                if (destActive >= _options.MaxConcurrencyPerDestination)
                {
                    deferredByCap++;
                    continue;
                }

                _activeGlobal++;
                _activeByDestination[candidate.DestinationDomain] = destActive + 1;
                dispatchQueue.Add((candidate, entry));
            }
        }
        finally
        {
            _stateGate.Release();
        }

        if (dispatchQueue.Count == 0)
        {
            return new SchedulerPumpReport(
                DispatchedCount: 0,
                DeliveredCount: 0,
                RetryScheduledCount: 0,
                ExpiredCount: expiredCount,
                TerminalFailedCount: 0,
                LoopRejectedCount: loopRejectedCount,
                DuplicateSuppressedCount: duplicateSuppressed,
                DeferredByDestinationCapCount: deferredByCap);
        }

        Task<ScheduledDeliveryState>[] tasks = dispatchQueue
            .Select(item => ExecuteDeliveryAsync(item.Record, item.Entry, cancellationToken))
            .ToArray();

        ScheduledDeliveryState[] outcomes = await Task.WhenAll(tasks).ConfigureAwait(false);

        int delivered = outcomes.Count(o => o == ScheduledDeliveryState.Delivered);
        int retryScheduled = outcomes.Count(o => o == ScheduledDeliveryState.RetryScheduled);
        int expiredAfterAttempt = outcomes.Count(o => o == ScheduledDeliveryState.Expired);
        int terminalFailed = outcomes.Count(o => o is ScheduledDeliveryState.FailedPermanent or ScheduledDeliveryState.PolicyBlocked);

        return new SchedulerPumpReport(
            DispatchedCount: dispatchQueue.Count,
            DeliveredCount: delivered,
            RetryScheduledCount: retryScheduled,
            ExpiredCount: expiredCount + expiredAfterAttempt,
            TerminalFailedCount: terminalFailed,
            LoopRejectedCount: loopRejectedCount,
            DuplicateSuppressedCount: duplicateSuppressed,
            DeferredByDestinationCapCount: deferredByCap);
    }

    public async Task<ScheduledDeliveryRecord?> GetRecordAsync(string spoolId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _records.GetValueOrDefault(spoolId);
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task<IReadOnlyList<ScheduledDeliveryRecord>> GetAllRecordsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _records.Values
                .OrderBy(r => r.CreatedAtUtc)
                .ThenBy(r => r.SpoolId, StringComparer.Ordinal)
                .ToArray();
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _stateGate.Dispose();
        }
    }

    private async Task<ScheduledDeliveryState> ExecuteDeliveryAsync(
        ScheduledDeliveryRecord record,
        SpoolEntry entry,
        CancellationToken cancellationToken)
    {
        try
        {
            int nextAttemptNumber = record.AttemptCount + 1;
            var request = new TransportSubmission
            {
                TenantId = "tenant_local_fixture",
                MessageId = record.MessageId,
                AttemptId = $"{record.MessageId}-attempt-{nextAttemptNumber}",
                RouteVersionId = "route_local_v1",
                SenderIdentityId = "sender_local_fixture",
                Recipient = new TransportRecipient
                {
                    RecipientId = $"rcpt-{record.SpoolId}",
                    Address = entry.RcptTo
                },
                ContentRef = $"spool://{record.SpoolId}",
                ContentHash = entry.PayloadSha256,
                RenderedMime = entry.UnstuffedMime,
                ExpiresAt = record.ExpiresAtUtc,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [TransportSubmission.TransportMetadataKeys.CorrelationId] = $"corr-{record.MessageId}"
                }
            };

            SubmissionResult result = await _transport.SubmitAsync(request, cancellationToken).ConfigureAwait(false);
            DateTimeOffset completedAt = _clock.GetUtcNow();

            ScheduledDeliveryRecord updated;
            bool acknowledgeSpool = false;

            switch (result.Outcome)
            {
                case SubmissionOutcome.AcceptedByTransport:
                    updated = record with
                    {
                        State = ScheduledDeliveryState.Delivered,
                        AttemptCount = nextAttemptNumber,
                        LastOutcome = result.Outcome.ToString(),
                        LastDiagnostic = result.PhaseEvidence,
                        TransportReceiptId = result.TransportReceiptId
                    };
                    acknowledgeSpool = true;
                    break;

                case SubmissionOutcome.NotAcceptedPermanent:
                    updated = record with
                    {
                        State = ScheduledDeliveryState.FailedPermanent,
                        AttemptCount = nextAttemptNumber,
                        LastOutcome = result.Outcome.ToString(),
                        LastDiagnostic = result.ProviderDiagnostic ?? result.PhaseEvidence
                    };
                    acknowledgeSpool = true;
                    break;

                case SubmissionOutcome.PolicyBlocked:
                    updated = record with
                    {
                        State = ScheduledDeliveryState.PolicyBlocked,
                        AttemptCount = nextAttemptNumber,
                        LastOutcome = result.Outcome.ToString(),
                        LastDiagnostic = result.ProviderDiagnostic ?? result.PhaseEvidence
                    };
                    acknowledgeSpool = true;
                    break;

                case SubmissionOutcome.NotAcceptedTransient:
                case SubmissionOutcome.Unknown:
                default:
                    TimeSpan delay = ComputeRetryDelay(nextAttemptNumber, result.RetryAfter);
                    DateTimeOffset nextAttemptAt = completedAt.Add(delay);
                    if (nextAttemptNumber >= _options.MaxAttempts || nextAttemptAt >= record.ExpiresAtUtc)
                    {
                        updated = record with
                        {
                            State = ScheduledDeliveryState.Expired,
                            AttemptCount = nextAttemptNumber,
                            NextAttemptAtUtc = nextAttemptAt,
                            LastOutcome = result.Outcome.ToString(),
                            LastDiagnostic = $"Exhausted retries or TTL after attempt {nextAttemptNumber}: {result.ProviderDiagnostic ?? result.PhaseEvidence}"
                        };
                        acknowledgeSpool = true;
                    }
                    else
                    {
                        updated = record with
                        {
                            State = ScheduledDeliveryState.RetryScheduled,
                            AttemptCount = nextAttemptNumber,
                            NextAttemptAtUtc = nextAttemptAt,
                            LastOutcome = result.Outcome.ToString(),
                            LastDiagnostic = result.ProviderDiagnostic ?? result.PhaseEvidence
                        };
                    }
                    break;
            }

            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                PersistRecord(updated);
                _records[updated.SpoolId] = updated;
            }
            finally
            {
                _stateGate.Release();
            }

            if (acknowledgeSpool)
            {
                await _spool.AcknowledgeDeliveredAsync(updated.SpoolId, cancellationToken).ConfigureAwait(false);
            }

            return updated.State;
        }
        finally
        {
            await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _activeGlobal = Math.Max(0, _activeGlobal - 1);
                if (_activeByDestination.TryGetValue(record.DestinationDomain, out int count))
                {
                    if (count <= 1)
                    {
                        _activeByDestination.Remove(record.DestinationDomain);
                    }
                    else
                    {
                        _activeByDestination[record.DestinationDomain] = count - 1;
                    }
                }
            }
            finally
            {
                _stateGate.Release();
            }
        }
    }

    private TimeSpan ComputeRetryDelay(int attemptNumber, TimeSpan? transportRetryAfter)
    {
        if (transportRetryAfter.HasValue && transportRetryAfter.Value > TimeSpan.Zero)
        {
            return transportRetryAfter.Value <= _options.EffectiveMaxRetryDelay
                ? transportRetryAfter.Value
                : _options.EffectiveMaxRetryDelay;
        }

        double multiplier = Math.Pow(2, Math.Max(0, attemptNumber - 1));
        double rawTicks = _options.EffectiveBaseRetryDelay.Ticks * multiplier;
        long cappedTicks = (long)Math.Min(rawTicks, _options.EffectiveMaxRetryDelay.Ticks);
        return TimeSpan.FromTicks(cappedTicks);
    }

    private bool DetectLoop(byte[] unstuffedMime, out string reason)
    {
        string text = Encoding.UTF8.GetString(unstuffedMime);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string headerBlock = headerEnd >= 0 ? text[..headerEnd] : text;
        string[] lines = headerBlock.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        int receivedHops = 0;
        foreach (string line in lines)
        {
            if (line.StartsWith("Received:", StringComparison.OrdinalIgnoreCase))
            {
                receivedHops++;
                if (line.Contains(_options.LocalMtaIdentity, StringComparison.OrdinalIgnoreCase))
                {
                    reason = $"Routing loop detected: Received header already contains '{_options.LocalMtaIdentity}'.";
                    return true;
                }
            }
            else if (line.StartsWith("X-Mailer-Loop-Trace:", StringComparison.OrdinalIgnoreCase) &&
                     line.Contains(_options.LocalMtaIdentity, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Routing loop detected: X-Mailer-Loop-Trace already contains '{_options.LocalMtaIdentity}'.";
                return true;
            }
        }

        if (receivedHops >= _options.MaxHops)
        {
            reason = $"Max hop count exceeded ({receivedHops} >= {_options.MaxHops}).";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    private void LoadPersistedStateAndReconcileSpool()
    {
        _records.Clear();
        _messageIdToSpoolId.Clear();

        foreach (string file in Directory.GetFiles(_stateDir, "*.json"))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(file);
                ScheduledDeliveryRecord? record = JsonSerializer.Deserialize<ScheduledDeliveryRecord>(bytes, SerializerOptions);
                if (record is null || string.IsNullOrWhiteSpace(record.SpoolId))
                {
                    continue;
                }

                _records[record.SpoolId] = record;
                if (!string.IsNullOrWhiteSpace(record.MessageId))
                {
                    _messageIdToSpoolId[record.MessageId] = record.SpoolId;
                }
            }
            catch
            {
                // Ignore malformed state files; DurableSpool remains authoritative for queued entries.
            }
        }
    }

    private void PersistRecord(ScheduledDeliveryRecord record)
    {
        string targetPath = Path.Combine(_stateDir, $"{record.SpoolId}.json");
        string tempPath = targetPath + ".tmp";
        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(record, SerializerOptions);
        File.WriteAllBytes(tempPath, serialized);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static string ExtractDomain(string emailAddress)
    {
        int atIndex = emailAddress.LastIndexOf('@');
        return atIndex >= 0 && atIndex < emailAddress.Length - 1
            ? emailAddress[(atIndex + 1)..].Trim().ToLowerInvariant()
            : "unknown.invalid";
    }
}
