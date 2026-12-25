using System.Net.Http;

namespace Mailer.Clients.DotNet;

/// <summary>
/// Configuration for the typed Mailer client. The host supplies the server-scoped API key
/// (configuration, user secrets or a secret store) at composition time; the library never
/// reads configuration, environment or a default key and never logs the credential.
/// </summary>
public sealed class MailerClientOptions
{
    /// <summary>API origin, e.g. <c>http://localhost:5080</c>; any path prefix is preserved.</summary>
    public string BaseUrl { get; init; } = string.Empty;

    /// <summary>Server-scoped API key. Required; never a query value and never embedded in code.</summary>
    public string ApiKey { get; init; } = string.Empty;

    /// <summary>Optional per-request timeout; defaults to 30 seconds in <see cref="MailerClient"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// Optional local handler for fakes and fixtures. Production hosts leave it null so the
    /// client owns its default handler. The handler is not disposed by the client.
    /// </summary>
    public HttpMessageHandler? Handler { get; init; }
}

/// <summary>
/// Composition helpers for the typed Mailer client. The client owns transport concerns and
/// never holds credentials; the host supplies them through <see cref="MailerClientOptions"/>,
/// typically from configuration bound in its composition root and registered in DI.
/// </summary>
public static class MailerClientExtensions
{
    /// <summary>
    /// Creates a client from server-injected options. The API key is required and is never
    /// defaulted or embedded; a blank base URL or key throws before a client is created.
    /// </summary>
    /// <param name="options">Server-injected base URL, API key and optional timeout.</param>
    /// <returns>A client ready to submit or read status; the caller owns disposal.</returns>
    /// <exception cref="ArgumentException">The base URL or API key is null, empty or whitespace.</exception>
    public static MailerClient Create(MailerClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            throw new ArgumentException("A base URL is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("An API key is required.", nameof(options));
        }

        return options.Handler is null
            ? new MailerClient(options.BaseUrl, options.ApiKey, options.Timeout)
            : new MailerClient(options.Handler, options.BaseUrl, options.ApiKey, options.Timeout);
    }
}