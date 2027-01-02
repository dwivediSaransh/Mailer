using System;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Mailer.Ports;

namespace Mailer.Transport.Ses;

/// <summary>
/// Real AWS SES v2 adapter for exactly one recipient submission.
///
/// The adapter is the only component in the solution that references the SES SDK: it builds the
/// provider-shaped request with <see cref="SesRequestMapper"/>, submits it once, and maps the
/// response or the provider exception with <see cref="SesOutcomeMapper"/>. It performs no retries
/// of its own and never passes a possibly accepted submission back to the SDK for automatic
/// retry, so an accepted or ambiguous handoff cannot be silently duplicated.
///
/// Construction is fail-closed: <see cref="Create"/> refuses local/test runtimes (a region or
/// endpoint configures a real SES client) and resolves credentials through the SDK default
/// chain. Injection exists for composition roots and tests that already own an SDK client; the
/// mode check still applies so an injected client cannot smuggle a real local submission.
/// </summary>
public sealed class AwsSesSubmitClient : ISesSubmitClient
{
    /// <summary>Automatic SDK retries for the submission call. Zero: retries are never safe here.</summary>
    public const int MaxAutomaticRetries = 0;

    private readonly IAmazonSimpleEmailServiceV2 _client;
    private readonly SesScopedConfig _scopedConfig;
    private readonly string _transportInstanceId;

    /// <summary>
    /// Creates an adapter around an existing SES v2 client.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="mode"/> is Local: a real client must not be constructed or used in a
    /// local/test runtime.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="client"/>, <paramref name="config"/> or <paramref name="transportInstanceId"/>
    /// is null, blank or whitespace.
    /// </exception>
    public AwsSesSubmitClient(
        SesRuntimeMode mode,
        IAmazonSimpleEmailServiceV2 client,
        SesScopedConfig config,
        string transportInstanceId)
    {
        if (mode == SesRuntimeMode.Local)
        {
            throw new InvalidOperationException(
                "Local/test runtimes must not use the real SES adapter: a region or endpoint "
                + "configures a real client. Inject the provider-neutral mock seam instead.");
        }

        _client = client ?? throw new ArgumentNullException(nameof(client));
        _scopedConfig = config ?? throw new ArgumentNullException(nameof(config));
        _transportInstanceId = RequireTransportInstanceId(transportInstanceId);
        RequireMatchingInstance(config, _transportInstanceId);
    }

    /// <summary>
    /// Builds a real SES v2 client with automatic retries disabled and returns the adapter.
    /// Local/test runtimes are refused before any client is constructed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The runtime is Local.</exception>
    /// <exception cref="ArgumentException">The region or service URL is malformed.</exception>
    public static AwsSesSubmitClient Create(
        SesRuntimeMode mode,
        string region,
        SesScopedConfig config,
        string transportInstanceId,
        string? serviceUrl = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        RequireMatchingInstance(config, transportInstanceId);
        SesClientOptions options = SesClientOptions.Create(mode, region, serviceUrl);
        AmazonSimpleEmailServiceV2Config clientConfig = CreateClientConfig(options);
        var client = new AmazonSimpleEmailServiceV2Client(clientConfig);
        return new AwsSesSubmitClient(mode, client, config, transportInstanceId);
    }

    private static void RequireMatchingInstance(SesScopedConfig config, string transportInstanceId)
    {
        if (config.Route is { } route && route.InstanceId != transportInstanceId)
        {
            throw new ArgumentException("The SES client instance differs from the tenant's pinned route.", nameof(transportInstanceId));
        }
    }

    /// <summary>
    /// Builds the SDK client configuration for a real remote client: the region/service URL from
    /// the validated options and zero automatic retries. Retries would re-submit a request whose
    /// acceptance is not proven, so they are disabled by construction rather than by convention.
    /// </summary>
    public static AmazonSimpleEmailServiceV2Config CreateClientConfig(SesClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        RegionEndpoint? region = RegionEndpoint.GetBySystemName(options.Region)
            ?? throw new ArgumentException($"Unknown AWS region '{options.Region}'.", nameof(options));

        var config = new AmazonSimpleEmailServiceV2Config
        {
            MaxErrorRetry = MaxAutomaticRetries,
        };

        if (options.ServiceUrl is not null)
        {
            // The SDK treats a custom service URL and a region as mutually exclusive endpoint
            // settings; setting the URL last would clear the region, so use one or the other.
            config.ServiceURL = options.ServiceUrl;
        }
        else
        {
            config.RegionEndpoint = region;
        }

        return config;
    }

    /// <summary>
    /// Submits one validated submission exactly once. A success with a message id yields a typed
    /// receipt; every definite or ambiguous provider failure throws
    /// <see cref="SesSubmitFailedException"/> carrying the neutral <see cref="SubmissionResult"/>.
    /// The submission call is never retried, including after a possible handoff.
    /// </summary>
    /// <exception cref="ArgumentException">The submission or scoped configuration is invalid.</exception>
    /// <exception cref="SesSubmitFailedException">
    /// SES rejected the submission, the outcome is ambiguous, or the transport failed.
    /// </exception>
    public async Task<SesSubmitReceipt> SubmitAsync(
        TransportSubmission request,
        CancellationToken cancellationToken)
    {
        SendEmailRequest sesRequest = SesRequestMapper.Map(request, _scopedConfig);

        // After the request exists, a failure may already represent a handed-off submission, so
        // every provider and transport failure is classified as AfterPossibleSend. Only the
        // pre-send mapper can prove otherwise, and it runs before this call.
        try
        {
            SendEmailResponse response = await _client
                .SendEmailAsync(sesRequest, cancellationToken)
                .ConfigureAwait(false);

            SubmissionResult result = SesOutcomeMapper.MapSendResponse(response, _transportInstanceId);
            if (result.Outcome != SubmissionOutcome.AcceptedByTransport)
            {
                throw new SesSubmitFailedException(result);
            }

            return new SesSubmitReceipt
            {
                TransportInstanceId = _transportInstanceId,
                ReceiptId = result.TransportReceiptId!,
                AcceptedAt = DateTimeOffset.UtcNow,
            };
        }
        catch (SesSubmitFailedException)
        {
            throw;
        }
        catch (AmazonServiceException exception)
        {
            throw new SesSubmitFailedException(
                SesOutcomeMapper.MapException(
                    exception,
                    _transportInstanceId,
                    SesRequestTiming.AfterPossibleSend));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new SesSubmitFailedException(
                SesOutcomeMapper.MapTransportFailure(
                    exception,
                    _transportInstanceId,
                    SesRequestTiming.AfterPossibleSend));
        }
    }

    private static string RequireTransportInstanceId(string transportInstanceId)
    {
        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        return transportInstanceId;
    }
}

/// <summary>
/// Signals that a submission was not accepted or its outcome is not proven. The exception carries
/// the neutral <see cref="SubmissionResult"/> so callers can apply the same retry/quarantine rules
/// as for every other transport without ever seeing an SDK type.
/// </summary>
public sealed class SesSubmitFailedException : Exception
{
    public SesSubmitFailedException(SubmissionResult result)
        : base($"SES submission not accepted ({result.Outcome}).")
    {
        Result = result;
    }

    public SubmissionResult Result { get; }
}