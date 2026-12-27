using System;
using System.Text;
using MimeKit;

namespace Mailer.Infrastructure;

/// <summary>
/// Mail classification controlling whether RFC 8058 unsubscribe headers are emitted.
/// </summary>
public enum UnsubscribeMailClass
{
    /// <summary>Transactional mail; unsubscribe headers are never emitted.</summary>
    Transactional = 0,

    /// <summary>Marketing or promotional mail; RFC 8058 one-click HTTPS POST headers are emitted.</summary>
    Marketing = 1
}

/// <summary>
/// Inputs for composing RFC 8058 <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c> headers.
/// </summary>
public sealed record UnsubscribeHeaderRequest
{
    /// <summary>Classification of the message. Transactional messages never receive unsubscribe headers.</summary>
    public required UnsubscribeMailClass MailClass { get; init; }

    /// <summary>
    /// HTTPS endpoint URI for one-click unsubscribe (for example <c>https://api.mailer.example/v1/unsubscribe</c>).
    /// Required when <see cref="MailClass"/> is <see cref="UnsubscribeMailClass.Marketing"/>.
    /// </summary>
    public Uri? EndpointUri { get; init; }

    /// <summary>
    /// Signed opaque unsubscribe token (such as one issued by <c>UnsubscribeTokenService</c>).
    /// Required when <see cref="MailClass"/> is <see cref="UnsubscribeMailClass.Marketing"/>.
    /// </summary>
    public string? SignedToken { get; init; }
}

/// <summary>
/// Result of composing RFC 8058 unsubscribe headers.
/// </summary>
public sealed record ComposedUnsubscribeHeaders
{
    /// <summary>True when unsubscribe headers were composed; false for transactional mail.</summary>
    public required bool IsIncluded { get; init; }

    /// <summary>Formatted <c>List-Unsubscribe</c> header value (<c>&lt;https://...&gt;</c>), or null when omitted.</summary>
    public string? ListUnsubscribe { get; init; }

    /// <summary>Formatted <c>List-Unsubscribe-Post</c> header value (<c>List-Unsubscribe=One-Click</c>), or null when omitted.</summary>
    public string? ListUnsubscribePost { get; init; }

    /// <summary>Resolved HTTPS unsubscribe URI including the signed token query parameter, or null when omitted.</summary>
    public Uri? UnsubscribeUri { get; init; }

    /// <summary>Shared omitted result for transactional mail.</summary>
    public static ComposedUnsubscribeHeaders Omitted { get; } = new()
    {
        IsIncluded = false,
        ListUnsubscribe = null,
        ListUnsubscribePost = null,
        UnsubscribeUri = null
    };
}

/// <summary>
/// Composes RFC 8058 one-click HTTPS POST unsubscribe headers for marketing mail while leaving
/// transactional mail untouched. Header signing (DKIM coverage) is enforced at the later seed gate.
/// </summary>
public sealed class UnsubscribeHeaderComposer
{
    /// <summary>RFC 8058 Section 3.2 required <c>List-Unsubscribe-Post</c> header value.</summary>
    public const string OneClickPostValue = "List-Unsubscribe=One-Click";

    /// <summary>Query parameter name carrying the signed opaque token.</summary>
    public const string TokenQueryParameter = "token";

    /// <summary>Upper bound on signed token length accepted for header composition.</summary>
    public const int MaxTokenLength = 4096;

    /// <summary>
    /// Composes RFC 8058 unsubscribe headers for <paramref name="request"/>.
    /// Returns <see cref="ComposedUnsubscribeHeaders.Omitted"/> for transactional mail.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A marketing request is missing a valid HTTPS <see cref="UnsubscribeHeaderRequest.EndpointUri"/>
    /// or <see cref="UnsubscribeHeaderRequest.SignedToken"/>, or contains unsafe characters.
    /// </exception>
    public ComposedUnsubscribeHeaders Compose(UnsubscribeHeaderRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.MailClass == UnsubscribeMailClass.Transactional)
        {
            return ComposedUnsubscribeHeaders.Omitted;
        }

        if (request.MailClass != UnsubscribeMailClass.Marketing)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.MailClass,
                "Unsupported unsubscribe mail class.");
        }

        Uri endpointUri = ValidateEndpointUri(request.EndpointUri);
        string signedToken = ValidateSignedToken(request.SignedToken);
        Uri fullUri = BuildUnsubscribeUri(endpointUri, signedToken);

        string listUnsubscribeValue = $"<{fullUri.AbsoluteUri}>";
        ValidateHeaderValue("List-Unsubscribe", listUnsubscribeValue);

        return new ComposedUnsubscribeHeaders
        {
            IsIncluded = true,
            ListUnsubscribe = listUnsubscribeValue,
            ListUnsubscribePost = OneClickPostValue,
            UnsubscribeUri = fullUri
        };
    }

    /// <summary>
    /// Composes RFC 8058 headers for <paramref name="request"/> and applies them to <paramref name="message"/>
    /// when included. Transactional messages are left completely unmodified.
    /// </summary>
    public ComposedUnsubscribeHeaders ApplyTo(MimeMessage message, UnsubscribeHeaderRequest request)
    {
        ArgumentNullException.ThrowIfNull(message);
        ComposedUnsubscribeHeaders headers = Compose(request);

        if (!headers.IsIncluded)
        {
            return headers;
        }

        message.Headers.Replace(HeaderId.ListUnsubscribe, headers.ListUnsubscribe!);
        message.Headers.Replace(HeaderId.ListUnsubscribePost, headers.ListUnsubscribePost!);
        return headers;
    }

    private static Uri ValidateEndpointUri(Uri? endpointUri)
    {
        if (endpointUri is null)
        {
            throw new ArgumentException(
                "An HTTPS endpoint URI is required for marketing unsubscribe headers.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        if (!endpointUri.IsAbsoluteUri)
        {
            throw new ArgumentException(
                "The unsubscribe endpoint URI must be an absolute HTTPS URI.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        if (!string.Equals(endpointUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"RFC 8058 one-click unsubscribe requires the https scheme, got '{endpointUri.Scheme}'.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        if (string.IsNullOrWhiteSpace(endpointUri.Host))
        {
            throw new ArgumentException(
                "The unsubscribe endpoint URI must include a host.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        if (!string.IsNullOrEmpty(endpointUri.UserInfo))
        {
            throw new ArgumentException(
                "The unsubscribe endpoint URI must not contain userinfo.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        if (!string.IsNullOrEmpty(endpointUri.Fragment))
        {
            throw new ArgumentException(
                "The unsubscribe endpoint URI must not contain a fragment.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        ValidateHeaderValue("EndpointUri", endpointUri.AbsoluteUri);

        if (HasQueryParameter(endpointUri.Query, TokenQueryParameter))
        {
            throw new ArgumentException(
                "The unsubscribe endpoint URI must not already contain a token query parameter.",
                nameof(UnsubscribeHeaderRequest.EndpointUri));
        }

        return endpointUri;
    }

    private static string ValidateSignedToken(string? signedToken)
    {
        if (string.IsNullOrWhiteSpace(signedToken))
        {
            throw new ArgumentException(
                "A signed opaque unsubscribe token is required for marketing mail.",
                nameof(UnsubscribeHeaderRequest.SignedToken));
        }

        if (signedToken.Length > MaxTokenLength)
        {
            throw new ArgumentException(
                $"The signed unsubscribe token exceeds the {MaxTokenLength}-character bound.",
                nameof(UnsubscribeHeaderRequest.SignedToken));
        }

        foreach (char ch in signedToken)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch == '<' || ch == '>')
            {
                throw new ArgumentException(
                    "The signed unsubscribe token contains invalid whitespace, control, or angle-bracket characters.",
                    nameof(UnsubscribeHeaderRequest.SignedToken));
            }
        }

        return signedToken;
    }

    private static Uri BuildUnsubscribeUri(Uri endpointUri, string signedToken)
    {
        string escapedToken = Uri.EscapeDataString(signedToken);
        var builder = new UriBuilder(endpointUri);
        string existingQuery = builder.Query.TrimStart('?');
        string tokenPair = $"{TokenQueryParameter}={escapedToken}";

        var queryBuilder = new StringBuilder();
        if (!string.IsNullOrEmpty(existingQuery))
        {
            queryBuilder.Append(existingQuery).Append('&');
        }

        queryBuilder.Append(tokenPair);
        builder.Query = queryBuilder.ToString();
        return builder.Uri;
    }

    private static bool HasQueryParameter(string query, string parameterName)
    {
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        ReadOnlySpan<char> span = query.AsSpan().TrimStart('?');
        while (!span.IsEmpty)
        {
            int amp = span.IndexOf('&');
            ReadOnlySpan<char> segment = amp >= 0 ? span[..amp] : span;
            int eq = segment.IndexOf('=');
            ReadOnlySpan<char> key = eq >= 0 ? segment[..eq] : segment;
            if (key.Equals(parameterName.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (amp < 0)
            {
                break;
            }

            span = span[(amp + 1)..];
        }

        return false;
    }

    private static void ValidateHeaderValue(string fieldName, string value)
    {
        foreach (char ch in value)
        {
            if (char.IsControl(ch))
            {
                throw new ArgumentException(
                    $"{fieldName} must not contain CR, LF, or other control characters.",
                    fieldName);
            }
        }
    }
}
