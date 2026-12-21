using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace Mailer.Infrastructure;

/// <summary>
/// AWS SQS implementation of <see cref="ISqsQueueClient"/>. It is a thin, id-only adapter: the
/// SDK sees a queue url and a JSON body built from the dispatch envelope's ids, content hash and
/// timestamps. The body never carries a message body, a recipient address or any provider value,
/// so a queue, a log or a receipt cannot leak message content.
///
/// Semantics, per the seam:
/// <list type="number">
/// <item>Send is idempotent per deduplication id: the seam passes the dispatch key as the SQS
/// deduplication id, and a repeat returns the original message id with
/// <see cref="SqsSendReceipt.IsDuplicate"/> set.</item>
/// <item>Receive hands out visible messages with a receipt handle and a fencing token equal to
/// SQS's <c>ApproximateReceiveCount</c>. A redelivery after visibility expiry gets a new handle
/// and a higher token.</item>
/// <item>Delete acks one lease. A receipt handle or token that is not the client's current lease
/// for that message is fenced and does not delete anything. A duplicate acknowledgement of an
/// already completed lease is reported as <see cref="SqsDeleteReceipt.AlreadyCompleted"/>.</item>
/// <item>ChangeMessageVisibility extends or expires the visibility deadline of one current lease.</item>
/// </list>
/// The client is transport-owned: it never holds message bodies, addresses or provider values
/// beyond the ids in the envelope, and it performs no credential resolution or I/O itself.
/// </summary>
public sealed class AwsSqsQueueClient : ISqsQueueClient
{
    private const int MaxLeaseEntries = 4096;

    private static readonly JsonSerializerOptions EnvelopeJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly IAmazonSQS _sqs;

    private readonly Dictionary<string, LeaseEntry> _leasesByHandle = new(StringComparer.Ordinal);

    private readonly Dictionary<string, LeaseEntry> _leasesByMessage = new(StringComparer.Ordinal);

    private readonly Queue<string> _leaseOrder = new();

    private readonly Dictionary<string, string> _sentDedup = new(StringComparer.Ordinal);

    private readonly Queue<string> _sentOrder = new();

    private readonly object _gate = new();

    private sealed record LeaseEntry(string DispatchId, string ReceiptHandle, long FencingToken, bool Completed);

    /// <summary>
    /// Creates the client around an injected SDK seam. Production composition passes a real
    /// <see cref="AmazonSQSClient"/>; tests pass a fake so no AWS endpoint, credential or network
    /// call is involved.
    /// </summary>
    public AwsSqsQueueClient(IAmazonSQS sqs)
    {
        _sqs = sqs ?? throw new ArgumentNullException(nameof(sqs));
    }

    /// <summary>
    /// Creates the client from a queue endpoint and runtime posture, invoking
    /// <paramref name="clientFactory"/> only after the local guard passes. In Local runtime the
    /// endpoint must be loopback/private (for example a local SQS emulator); a blank or public
    /// endpoint is refused before any client exists. Remote runtime may use the default or a
    /// public endpoint.
    /// </summary>
    public static AwsSqsQueueClient Create(
        RuntimeMode mode,
        string? endpointUrl,
        Func<IAmazonSQS> clientFactory)
    {
        ArgumentNullException.ThrowIfNull(clientFactory);

        EnsureLocalConstructionIsAllowed(mode, endpointUrl);

        return new AwsSqsQueueClient(clientFactory());
    }

    private static void EnsureLocalConstructionIsAllowed(RuntimeMode mode, string? endpointUrl)
    {
        if (mode == RuntimeMode.Remote)
        {
            return;
        }

        if (mode != RuntimeMode.Local)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported runtime mode.");
        }

        if (string.IsNullOrWhiteSpace(endpointUrl))
        {
            throw new LocalTransportGuardException(new[]
            {
                "Local runtime requires an explicit loopback/private SQS endpoint; the default AWS endpoint would construct a real client."
            });
        }

        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !IsLocalEndpoint(uri))
        {
            throw new LocalTransportGuardException(new[]
            {
                $"Local runtime SQS endpoint '{Bounded(endpointUrl)}' is not loopback/private; refusing to construct a real SQS client."
            });
        }
    }

    private static bool IsLocalEndpoint(Uri uri)
    {
        string host = uri.Host;

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (host.StartsWith('[') && host.EndsWith(']'))
        {
            host = host[1..^1];
        }

        if (!IPAddress.TryParse(host, out IPAddress? address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Loopback) || address.IsIPv6LinkLocal)
            {
                return true;
            }

            byte[] bytes = address.GetAddressBytes();
            return (bytes[0] >= 0xfc && bytes[0] <= 0xfd) ||
                   (bytes[0] == 0xfe && (bytes[1] & 0xc0) == 0xc0);
        }

        byte[] ipv4 = address.GetAddressBytes();
        return ipv4[0] == 127 ||
               ipv4[0] == 10 ||
               (ipv4[0] == 192 && ipv4[1] == 168) ||
               (ipv4[0] == 172 && ipv4[1] >= 16 && ipv4[1] <= 31);
    }

    public async Task<SqsSendReceipt> SendMessageAsync(SqsSendRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        SqsMessageEnvelope envelope = request.Envelope;

        SendMessageRequest sendRequest = new()
        {
            QueueUrl = request.QueueUrl,
            MessageBody = JsonSerializer.Serialize(ToWire(envelope), EnvelopeJson),
            MessageDeduplicationId = request.MessageDeduplicationId
        };

        SendMessageResponse response = await WrapAsync(() => _sqs.SendMessageAsync(sendRequest, cancellationToken));

        string? messageId = response.MessageId;
        if (string.IsNullOrWhiteSpace(messageId))
        {
            throw new SqsQueueUnavailableException("The queue did not return a message id.");
        }

        bool duplicate;
        lock (_gate)
        {
            duplicate = _sentDedup.TryGetValue(request.MessageDeduplicationId, out string? original) &&
                        string.Equals(original, messageId, StringComparison.Ordinal);
            if (!duplicate)
            {
                _sentDedup[request.MessageDeduplicationId] = messageId;
                _sentOrder.Enqueue(request.MessageDeduplicationId);
                EvictSentLocked();
            }
        }

        return new SqsSendReceipt
        {
            MessageId = messageId,
            IsDuplicate = duplicate,
            SentAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<IReadOnlyList<SqsReceivedMessage>> ReceiveMessagesAsync(
        SqsReceiveRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.MaxNumberOfMessages < 1 || request.MaxNumberOfMessages > 10)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), request.MaxNumberOfMessages, "MaxNumberOfMessages must be between 1 and 10.");
        }

        if (request.VisibilityTimeout <= TimeSpan.Zero || request.VisibilityTimeout > TimeSpan.FromHours(12))
        {
            throw new ArgumentOutOfRangeException(
                nameof(request), request.VisibilityTimeout, "VisibilityTimeout must be between 0 and 12 hours.");
        }

        ReceiveMessageResponse response = await WrapAsync(() => _sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = request.QueueUrl,
                MaxNumberOfMessages = request.MaxNumberOfMessages,
                VisibilityTimeout = (int)request.VisibilityTimeout.TotalSeconds,
                WaitTimeSeconds = 0,
                MessageSystemAttributeNames = [MessageSystemAttributeName.ApproximateReceiveCount]
            },
            cancellationToken));

        var received = new List<SqsReceivedMessage>(response.Messages.Count);
        DateTimeOffset now = DateTimeOffset.UtcNow;

        foreach (Message message in response.Messages)
        {
            string messageId = message.MessageId ?? string.Empty;
            string receiptHandle = message.ReceiptHandle ?? string.Empty;
            string body = message.Body ?? string.Empty;

            if (string.IsNullOrWhiteSpace(messageId) ||
                string.IsNullOrWhiteSpace(receiptHandle) ||
                string.IsNullOrWhiteSpace(body))
            {
                throw new SqsQueueUnavailableException("The queue returned an incomplete message.");
            }

            SqsMessageEnvelope envelope = ParseEnvelope(body);
            if (!string.Equals(envelope.TenantId, request.TenantId, StringComparison.Ordinal))
            {
                // The seam is tenant-scoped. Leave another tenant's message untouched; the
                // composition must use a tenant-scoped queue for exact batching.
                continue;
            }

            long receiveCount = 1;
            if (message.Attributes.TryGetValue(
                    MessageSystemAttributeName.ApproximateReceiveCount.ToString(),
                    out string? raw) &&
                long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                receiveCount = parsed;
            }

            LeaseEntry lease = new(messageId, receiptHandle, receiveCount, Completed: false);

            lock (_gate)
            {
                if (_leasesByMessage.TryGetValue(messageId, out LeaseEntry? previous) &&
                    !string.Equals(previous.ReceiptHandle, receiptHandle, StringComparison.Ordinal))
                {
                    _leasesByHandle.Remove(previous.ReceiptHandle);
                }

                _leasesByHandle[receiptHandle] = lease;
                _leasesByMessage[messageId] = lease;
                _leaseOrder.Enqueue(receiptHandle);
                EvictLeasesLocked();
            }

            received.Add(new SqsReceivedMessage
            {
                MessageId = messageId,
                ReceiptHandle = receiptHandle,
                FencingToken = receiveCount,
                                Envelope = envelope,
                                ReceiveCount = (int)receiveCount,
                                ExpiresAt = now + request.VisibilityTimeout
            });
        }

        return received;
    }

    public async Task<SqsDeleteReceipt> DeleteMessageAsync(SqsDeleteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string dispatchId = request.DispatchId ?? string.Empty;
        string receiptHandle = request.ReceiptHandle ?? string.Empty;

        if (string.IsNullOrWhiteSpace(dispatchId) ||
            string.IsNullOrWhiteSpace(receiptHandle) ||
            request.FencingToken <= 0)
        {
            return Fenced(receiptHandle);
        }

        LeaseEntry? lease;
        lock (_gate)
        {
            _leasesByHandle.TryGetValue(receiptHandle, out lease);
        }

        if (lease is null)
        {
            return Fenced(receiptHandle);
        }

        if (lease.Completed)
        {
            return new SqsDeleteReceipt
            {
                ReceiptHandle = receiptHandle,
                Deleted = false,
                AlreadyCompleted = true,
                LeaseFenced = false
            };
        }

        if (lease.DispatchId != dispatchId || lease.FencingToken != request.FencingToken)
        {
            return Fenced(receiptHandle);
        }

        try
        {
            await _sqs.DeleteMessageAsync(
                new DeleteMessageRequest
                {
                    QueueUrl = request.QueueUrl,
                    ReceiptHandle = receiptHandle
                },
                cancellationToken);
        }
        catch (ReceiptHandleIsInvalidException)
        {
            return Fenced(receiptHandle);
        }
        catch (AmazonServiceException)
        {
            throw new SqsQueueUnavailableException("The SQS request failed.");
        }

        lock (_gate)
        {
            _leasesByHandle[receiptHandle] = lease with { Completed = true };
            _leasesByMessage[dispatchId] = lease with { Completed = true };
        }

        return new SqsDeleteReceipt
        {
            ReceiptHandle = receiptHandle,
            Deleted = true,
            AlreadyCompleted = false,
            LeaseFenced = false
        };
    }

    public async Task<bool> ChangeMessageVisibilityAsync(
        SqsVisibilityRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string receiptHandle = request.ReceiptHandle ?? string.Empty;

        if (string.IsNullOrWhiteSpace(receiptHandle) || request.FencingToken <= 0)
        {
            return false;
        }

        LeaseEntry? lease;
        lock (_gate)
        {
            _leasesByHandle.TryGetValue(receiptHandle, out lease);
        }

        if (lease is null || lease.Completed || lease.FencingToken != request.FencingToken)
        {
            return false;
        }

        try
        {
            await _sqs.ChangeMessageVisibilityAsync(
                new ChangeMessageVisibilityRequest
                {
                    QueueUrl = request.QueueUrl,
                    ReceiptHandle = receiptHandle,
                    VisibilityTimeout = (int)request.VisibilityTimeout.TotalSeconds
                },
                cancellationToken);
            return true;
        }
        catch (ReceiptHandleIsInvalidException)
        {
            return false;
        }
        catch (AmazonServiceException)
        {
            throw new SqsQueueUnavailableException("The SQS request failed.");
        }
    }

    private static SqsDeleteReceipt Fenced(string receiptHandle) => new()
    {
        ReceiptHandle = receiptHandle,
        Deleted = false,
        AlreadyCompleted = false,
        LeaseFenced = true
    };

    private static async Task<T> WrapAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (AmazonServiceException)
        {
            throw new SqsQueueUnavailableException("The SQS request failed.");
        }
    }

    private void EvictSentLocked()
    {
        while (_sentDedup.Count >= MaxLeaseEntries && _sentOrder.Count > 0)
        {
            string oldest = _sentOrder.Dequeue();
            _sentDedup.Remove(oldest);
        }
    }

    private void EvictLeasesLocked()
    {
        while (_leasesByHandle.Count >= MaxLeaseEntries && _leaseOrder.Count > 0)
        {
            string oldest = _leaseOrder.Dequeue();
            if (!_leasesByHandle.Remove(oldest))
            {
                continue;
            }

            string? staleMessage = null;
            foreach (KeyValuePair<string, LeaseEntry> pair in _leasesByMessage)
            {
                if (string.Equals(pair.Value.ReceiptHandle, oldest, StringComparison.Ordinal))
                {
                    staleMessage = pair.Key;
                    break;
                }
            }

            if (staleMessage is not null)
            {
                _leasesByMessage.Remove(staleMessage);
            }
        }
    }

    private static SqsMessageEnvelope ParseEnvelope(string body)
    {
        try
        {
            WireEnvelope? wire = JsonSerializer.Deserialize<WireEnvelope>(body, EnvelopeJson);
            if (wire is null ||
                string.IsNullOrWhiteSpace(wire.DispatchKey) ||
                string.IsNullOrWhiteSpace(wire.TenantId) ||
                string.IsNullOrWhiteSpace(wire.MessageId) ||
                string.IsNullOrWhiteSpace(wire.AttemptId) ||
                string.IsNullOrWhiteSpace(wire.RouteVersionId) ||
                string.IsNullOrWhiteSpace(wire.RecipientId) ||
                string.IsNullOrWhiteSpace(wire.ContentHash))
            {
                throw new JsonException("Missing required id fields.");
            }

            return new SqsMessageEnvelope
            {
                DispatchKey = wire.DispatchKey,
                TenantId = wire.TenantId,
                MessageId = wire.MessageId,
                AttemptId = wire.AttemptId,
                RouteVersionId = wire.RouteVersionId,
                RecipientId = wire.RecipientId,
                ContentHash = wire.ContentHash,
                NotBefore = wire.NotBefore
            };
        }
        catch (JsonException)
                {
                    // Fixed text only: the body is ids and must never be echoed back.
                    throw new SqsQueueUnavailableException("The queue returned a message with an invalid envelope.");
                }
    }

    private static WireEnvelope ToWire(SqsMessageEnvelope envelope) => new()
    {
        DispatchKey = envelope.DispatchKey,
        TenantId = envelope.TenantId,
        MessageId = envelope.MessageId,
        AttemptId = envelope.AttemptId,
        RouteVersionId = envelope.RouteVersionId,
        RecipientId = envelope.RecipientId,
        ContentHash = envelope.ContentHash,
        NotBefore = envelope.NotBefore
    };

    private sealed record WireEnvelope
    {
        public required string DispatchKey { get; init; }

        public required string TenantId { get; init; }

        public required string MessageId { get; init; }

        public required string AttemptId { get; init; }

        public required string RouteVersionId { get; init; }

        public required string RecipientId { get; init; }

        public required string ContentHash { get; init; }

        public required DateTimeOffset NotBefore { get; init; }
    }

    private static string Bounded(string value) =>
        value.Length <= 200 ? value : string.Concat(value.AsSpan(0, 200), "...");
}