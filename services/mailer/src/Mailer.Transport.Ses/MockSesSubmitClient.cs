using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Transport.Ses;

/// <summary>
/// Deterministic single-use mock for the SES request seam. It performs no I/O: it records
/// the one envelope it is given and answers with a typed receipt derived from that
/// envelope's canonical bytes. Same envelope yields the same receipt on a fresh instance;
/// a distinct attempt or content yields a distinct receipt. It never opens a socket, never
/// resolves DNS and never performs a network call, and it keeps only the first request: a
/// second submission is refused so an unrecorded handoff cannot hide.
/// </summary>
public sealed class MockSesSubmitClient : ISesSubmitClient
{
    public const string DefaultTransportInstanceId = "ses_fixture_local";

    private const string ReceiptPrefix = "ses-fixture-receipt-";

    private readonly object _gate = new();

    private TransportSubmission? _capturedRequest;

    private int _captureCount;

    /// <summary>
    /// Creates a mock. The instance id is echoed on every receipt so a test can tell the
    /// mock apart from a real adapter; it is never a provider identifier.
    /// </summary>
    public MockSesSubmitClient(string transportInstanceId = DefaultTransportInstanceId)
    {
        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        TransportInstanceId = transportInstanceId;
    }

    public string TransportInstanceId { get; }

    public bool IsConsumed => Volatile.Read(ref _captureCount) > 0;

    public int CaptureCount => Volatile.Read(ref _captureCount);

    /// <summary>The single captured envelope, or null before the first successful submission.</summary>
    public TransportSubmission? CapturedRequest
    {
        get
        {
            lock (_gate)
            {
                return _capturedRequest;
            }
        }
    }

    /// <summary>
    /// Captures exactly one envelope and returns its typed receipt. Validation and the
    /// cancellation check run before capture, so a rejected or canceled submission is not a
    /// handoff. A second submission on the same instance is refused.
    /// </summary>
    public Task<SesSubmitReceipt> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransportSubmission.Invariants.Validate(request);

        lock (_gate)
        {
            if (_capturedRequest is not null)
            {
                throw new InvalidOperationException(
                    "MockSesSubmitClient is single-use: it captures exactly one request. "
                    + "Construct a fresh instance for another submission.");
            }

            _capturedRequest = request;
            Volatile.Write(ref _captureCount, 1);
        }

        return Task.FromResult(BuildReceipt(request));
    }

    private SesSubmitReceipt BuildReceipt(TransportSubmission request)
    {
        string contentHash = Convert.ToHexString(SHA256.HashData(request.RenderedMime)).ToLowerInvariant();

        string metadata = string.Join(
            "\u001e",
            request.Metadata.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "=" + pair.Value));

        string canonical = string.Join(
            "\u001f",
            TransportInstanceId,
            request.TenantId,
            request.MessageId,
            request.AttemptId,
            request.RouteVersionId,
            request.SenderIdentityId,
            request.Recipient.RecipientId,
            request.ContentRef,
            request.ContentHash,
            contentHash,
            metadata);

        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();

        return new SesSubmitReceipt
        {
            TransportInstanceId = TransportInstanceId,
            ReceiptId = ReceiptPrefix + digest,
            AcceptedAt = DateTimeOffset.UtcNow
        };
    }
}