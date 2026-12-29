using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Clients.DotNet;
using Mailer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused DI/composition coverage for the typed .NET client (MLR-0090). The test builds a real
/// service container, supplies the server-scoped API key through options, resolves the client,
/// and exercises the injected credentials, bounded timeout, cancellation and absence of an
/// embedded key against a local fake handler. No provider, live API or database is involved.
/// </summary>
public sealed class DotNetClientDiTests
{
    private const string InjectedKey = "di-injected-test_key";
    private static readonly Guid MessageId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid RecipientId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static MessageIntakeDto Intake() => new()
    {
        SenderIdentityId = MessageId.ToString("D"),
        Recipients = new List<MessageRecipientDto>
        {
            new() { Address = "ada@invalid.test" },
        },
        TemplateId = "welcome",
        TemplateVersion = 1,
        Variables = new Dictionary<string, string> { ["name"] = "Ada" },
    };

    private static string AcceptedJson() =>
        $$"""{"messageId":"{{MessageId}}","status":"queued","recipientIds":["{{RecipientId}}"],"acceptedAt":"2026-12-23T10:00:00Z"}""";

    private static ServiceProvider BuildProvider(MailerClientOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton(options);
        services.AddTransient<MailerClient>(serviceProvider =>
            MailerClientExtensions.Create(serviceProvider.GetRequiredService<MailerClientOptions>()));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Resolved_Client_Sends_Injected_Key_And_Enforces_Configured_Timeout()
    {
        var handler = new RecordingHandler(TimeSpan.FromSeconds(10));
        var options = new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = InjectedKey,
            Timeout = TimeSpan.FromMilliseconds(250),
            Handler = handler,
        };

        using ServiceProvider provider = BuildProvider(options);
        using MailerClient client = provider.GetRequiredService<MailerClient>();

        long started = Stopwatch.GetTimestamp();
        MailerClientException exception = await Assert.ThrowsAsync<MailerClientException>(
            () => client.SubmitAsync(Intake(), "di-timeout"));
        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);

        Assert.True(exception.IsTimeout);
        Assert.Null(exception.StatusCode);
        Assert.Contains("timed out", exception.Message, StringComparison.Ordinal);
        Assert.Contains("same Idempotency-Key", exception.Message, StringComparison.Ordinal);
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"The configured timeout was not bounded: {elapsed}.");

        RecordedRequest request = Assert.Single(handler.Requests);
        Assert.Equal("/v1/messages", request.RequestUri.AbsolutePath);
        Assert.Empty(request.RequestUri.Query);
        Assert.Equal(InjectedKey, request.Header("X-Api-Key"));
        Assert.Equal("di-timeout", request.Header("Idempotency-Key"));
        Assert.Contains("ada@invalid.test", request.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Resolved_Client_Does_Not_Send_When_Caller_Is_Already_Cancelled()
    {
        var handler = new RecordingHandler(Timeout.InfiniteTimeSpan);
        var options = new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = InjectedKey,
            Handler = handler,
        };

        using ServiceProvider provider = BuildProvider(options);
        using MailerClient client = provider.GetRequiredService<MailerClient>();

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.SubmitAsync(Intake(), "di-cancel", cancellation.Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Resolved_Client_Propagates_Cancellation_After_Request_Start()
    {
        var handler = new RecordingHandler(Timeout.InfiniteTimeSpan);
        var options = new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = InjectedKey,
            Handler = handler,
        };
        using ServiceProvider provider = BuildProvider(options);
        using MailerClient client = provider.GetRequiredService<MailerClient>();
        using var cancellation = new CancellationTokenSource();

        Task<MessageAcceptedDto> pending = client.SubmitAsync(Intake(), "di-cancel-started", cancellation.Token);
        await handler.RequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void Composition_Rejects_Null_Or_Blank_Credentials_Instead_Of_Using_A_Default()
    {
        Assert.Throws<ArgumentNullException>(() => MailerClientExtensions.Create(null!));
        Assert.Throws<ArgumentException>(() => MailerClientExtensions.Create(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = "   ",
        }));
        Assert.Throws<ArgumentException>(() => MailerClientExtensions.Create(new MailerClientOptions
        {
            BaseUrl = "   ",
            ApiKey = InjectedKey,
        }));
    }

    [Fact]
    public void DI_Resolution_Without_A_Key_Fails_Instead_Of_Falling_Back_To_A_Default()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new MailerClientOptions
        {
            BaseUrl = "http://localhost:5080",
            ApiKey = string.Empty,
        });
        services.AddTransient<MailerClient>(serviceProvider =>
            MailerClientExtensions.Create(serviceProvider.GetRequiredService<MailerClientOptions>()));

        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Throws<ArgumentException>(() => provider.GetRequiredService<MailerClient>());
    }

    [Fact]
    public void Client_Assembly_Does_Not_Contain_The_Injected_Key_As_A_Literal()
    {
        byte[] assembly = File.ReadAllBytes(typeof(MailerClient).Assembly.Location);

        Assert.False(ContainsLiteral(assembly, InjectedKey));
        Assert.False(ContainsLiteral(assembly, InjectedKey.ToUpperInvariant()));
    }

    private static bool ContainsLiteral(byte[] haystack, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        byte[] utf16 = Encoding.Unicode.GetBytes(value);
        return Contains(haystack, utf8) || Contains(haystack, utf16);
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        for (int offset = 0; offset <= haystack.Length - needle.Length; offset++)
        {
            int index = 0;
            while (index < needle.Length && haystack[offset + index] == needle[index])
            {
                index++;
            }

            if (index == needle.Length)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri RequestUri,
        HttpRequestHeaders Headers,
        string Body)
    {
        public string? Header(string name) =>
            Headers.TryGetValues(name, out IEnumerable<string>? values) ? string.Join(",", values) : null;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly TimeSpan _delay;

        public RecordingHandler(TimeSpan delay) => _delay = delay;

        public List<RecordedRequest> Requests { get; } = new();

        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers, body));
            RequestStarted.TrySetResult();
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(false);

            return Json(HttpStatusCode.Accepted, AcceptedJson());
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}