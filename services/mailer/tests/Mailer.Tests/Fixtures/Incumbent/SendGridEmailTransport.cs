using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Tenancy;
using Mailer.Ports;

namespace Mailer.Tests.Fixtures.Incumbent;

/// <summary>
/// Local-only SendGrid v3 <c>/v3/mail/send</c> mock adapter implementing <see cref="IEmailTransport"/>
/// against an injected <see cref="HttpMessageHandler"/>. Kept strictly in the test assembly and
/// never registered in production DI or routing. Performs at most one HTTP attempt per
/// <see cref="SubmitAsync"/> call and maps ambiguous outcomes to <see cref="SubmissionOutcome.Unknown"/>
/// with no blind retry.
/// </summary>
public sealed class SendGridEmailTransport : IEmailTransport, IDisposable
{
    private static readonly Uri DefaultBaseAddress = new("https://sendgrid.local.invalid/");

    private readonly HttpClient _httpClient;
    private readonly Scope _scope;
    private readonly string _fromEmail;
    private readonly string _transportInstanceId;

    public SendGridEmailTransport(
        HttpMessageHandler httpHandler,
        Scope scope,
        string fromEmail,
        string transportInstanceId = "sendgrid-local-fixture",
        Uri? baseAddress = null)
    {
        ArgumentNullException.ThrowIfNull(httpHandler);

        if (scope.Equals(default(Scope)))
        {
            throw new ArgumentException("A valid non-default Scope is required.", nameof(scope));
        }

        if (string.IsNullOrWhiteSpace(fromEmail))
        {
            throw new ArgumentException("FromEmail is required.", nameof(fromEmail));
        }

        if (string.IsNullOrWhiteSpace(transportInstanceId))
        {
            throw new ArgumentException("TransportInstanceId is required.", nameof(transportInstanceId));
        }

        _scope = scope;
        _fromEmail = fromEmail.Trim();
        _transportInstanceId = transportInstanceId.Trim();
        _httpClient = new HttpClient(httpHandler, disposeHandler: false)
        {
            BaseAddress = baseAddress ?? DefaultBaseAddress
        };
    }

    public async Task<SubmissionResult> SubmitAsync(
        TransportSubmission request,
        CancellationToken cancellationToken)
    {
        TransportSubmission.Invariants.Validate(request);

        string payloadJson = BuildPayloadJson(request);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "v3/mail/send")
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };

        SendGridResponseSnapshot snapshot;
        try
        {
            using HttpResponseMessage response = await _httpClient
                .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            int statusCode = (int)response.StatusCode;
            string? messageIdHeader = response.Headers.TryGetValues("X-Message-Id", out IEnumerable<string>? headerValues)
                ? headerValues.FirstOrDefault()
                : null;

            TimeSpan? retryAfter = ResolveRetryAfter(response);
            string? errorMessage = null;
            if (statusCode != 202)
            {
                string body = response.Content is null
                    ? string.Empty
                    : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

                errorMessage = string.IsNullOrWhiteSpace(body)
                    ? response.ReasonPhrase
                    : body;
            }

            snapshot = new SendGridResponseSnapshot
            {
                StatusCode = statusCode,
                MessageIdHeader = messageIdHeader,
                RetryAfter = retryAfter,
                ErrorMessage = errorMessage
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            snapshot = new SendGridResponseSnapshot
            {
                TimedOutAfterWrite = true,
                ErrorMessage = ex.Message
            };
        }
        catch (HttpRequestException ex)
        {
            snapshot = new SendGridResponseSnapshot
            {
                TimedOutAfterWrite = true,
                ErrorMessage = ex.Message
            };
        }

        SendGridScopedReceipt receipt = SendGridRequestMapper.MapToScopedReceipt(
            snapshot,
            _scope,
            _transportInstanceId,
            request.AttemptId);

        return receipt.Result;
    }

    public void Dispose() => _httpClient.Dispose();

    private string BuildPayloadJson(TransportSubmission request)
    {
        var customArgs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["attempt_id"] = request.AttemptId,
            ["message_id"] = request.MessageId,
            ["tenant_id"] = request.TenantId
        };

        var personalization = new Dictionary<string, object?>
        {
            ["to"] = new[] { new Dictionary<string, string> { ["email"] = request.Recipient.Address } },
            ["custom_args"] = customArgs
        };

        var body = new Dictionary<string, object?>
        {
            ["from"] = new Dictionary<string, string> { ["email"] = _fromEmail },
            ["personalizations"] = new[] { personalization }
        };

        if (request.Metadata.TryGetValue(TransportSubmission.TransportMetadataKeys.TemplateId, out string? templateId)
            && !string.IsNullOrWhiteSpace(templateId))
        {
            body["template_id"] = templateId;
        }
        else
        {
            body["subject"] = "Local fixture transactional message";
            body["content"] = new[]
            {
                new Dictionary<string, string>
                {
                    ["type"] = "text/plain",
                    ["value"] = Encoding.UTF8.GetString(request.RenderedMime)
                }
            };
        }

        return JsonSerializer.Serialize(body);
    }

    private static TimeSpan? ResolveRetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter?.Delta is { TotalSeconds: > 0 } delta)
        {
            return delta;
        }

        if (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
        {
            TimeSpan remaining = retryDate - DateTimeOffset.UtcNow;
            if (remaining.TotalSeconds > 0)
            {
                return remaining;
            }
        }

        return null;
    }
}
