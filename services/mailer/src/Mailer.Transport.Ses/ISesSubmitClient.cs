using System;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Ports;

namespace Mailer.Transport.Ses;

/// <summary>
/// Provider seam for exactly one SES submission. The seam is provider-neutral on the
/// caller side: it takes the canonical <see cref="TransportSubmission"/> envelope and
/// returns a typed receipt. No AWS SDK type, no HTTP client and no network I/O belong in
/// this contract; the adapter owns credentials, endpoint and the SES request shape.
/// </summary>
public interface ISesSubmitClient
{
    /// <summary>
    /// Submits one pre-admitted recipient. The adapter resolves its own credentials,
    /// return path and provider configuration; none of that is carried in the request.
    /// </summary>
    Task<SesSubmitReceipt> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken);
}

/// <summary>
/// Typed receipt of one accepted SES submission. <see cref="ReceiptId"/> is an opaque
/// transport-issued correlation string; it is never a provider object and never carries
/// credentials or request content. <see cref="AcceptedAt"/> is the adapter's local
/// observation time, not a provider timestamp claim.
/// </summary>
public sealed record SesSubmitReceipt
{
    public required string TransportInstanceId { get; init; }

    public required string ReceiptId { get; init; }

    public required DateTimeOffset AcceptedAt { get; init; }

    /// <summary>Applies the receipt invariants: non-blank ids, bounded opaque receipt, real time.</summary>
    public static class Invariants
    {
        public const int MaxReceiptIdLength = 512;

        public static void Validate(SesSubmitReceipt receipt)
        {
            ArgumentNullException.ThrowIfNull(receipt);

            if (string.IsNullOrWhiteSpace(receipt.TransportInstanceId))
            {
                throw new ArgumentException("TransportInstanceId is required.", nameof(receipt));
            }

            if (string.IsNullOrWhiteSpace(receipt.ReceiptId))
            {
                throw new ArgumentException("ReceiptId is required.", nameof(receipt));
            }

            if (receipt.ReceiptId.Length > MaxReceiptIdLength)
            {
                throw new ArgumentException(
                    $"ReceiptId must be at most {MaxReceiptIdLength} characters.",
                    nameof(receipt));
            }

            if (receipt.AcceptedAt == default)
            {
                throw new ArgumentException("AcceptedAt must be a real timestamp.", nameof(receipt));
            }
        }
    }
}