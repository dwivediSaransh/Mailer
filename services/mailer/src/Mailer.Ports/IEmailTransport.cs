using System.Threading;
using System.Threading.Tasks;

namespace Mailer.Ports;

/// <summary>
/// Provider-neutral submission port. An adapter submits one pre-admitted recipient and
/// returns one typed outcome. It must not claim inbox delivery, and it must not retry a
/// submission that may already have been handed off; ambiguous results are resolved
/// through the feedback/reconciliation ports, never by a blind resend.
/// </summary>
public interface IEmailTransport
{
    /// <summary>
    /// Submits exactly one recipient's pre-rendered content. The adapter resolves its own
    /// credentials, return path and provider configuration from the composition root;
    /// none of that is carried in <paramref name="request"/>.
    /// </summary>
    Task<SubmissionResult> SubmitAsync(TransportSubmission request, CancellationToken cancellationToken);
}
