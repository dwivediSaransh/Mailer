using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Webhooks;
using Mailer.Contracts;
using Mailer.Infrastructure.Webhooks;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0164: allowlisted HTTPS webhook dispatch with private IP,
/// DNS-rebinding, and redirect blocking under a bounded timeout using mocked transport and DNS.
/// </summary>
public sealed class WebhookDispatcherTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    // 93.184.216.34 (publicly routable documentation-free range, used purely with mock transport/DNS)
    private static readonly IPAddress RoutablePublicIp = IPAddress.Parse("93.184.216.34");
    private static readonly IPAddress RoutablePublicIpv6 = IPAddress.Parse("2606:2800:220:1:248:1893:25c8:1946");

    private static WebhookSigner CreateSigner()
    {
        var key = new byte[WebhookSigningOptions.RequiredKeySizeBytes];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(0x21 + i);
        }

        return new WebhookSigner(new WebhookSigningOptions(key), new FixedTimeProvider(FixedNow));
    }

    private static WebhookEvent SampleWebhookEvent() =>
        WebhookEvent.FromDeliveryEvent(new DeliveryEvent
        {
            EventId = "evt_dispatch_01",
            TenantId = "ten_alpha",
            MessageId = "msg_001",
            RecipientId = "rcp_001",
            AttemptId = "atm_001",
            RouteVersionId = "rte_v1",
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = FixedNow.AddSeconds(-5),
            ObservedAt = FixedNow,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = "mailer.local.fixture",
            SourceEventId = "src_evt_01",
            Quarantined = false
        }, correlationId: "corr-dispatch-01");

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubDnsResolver(Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> handler)
        : IWebhookDnsResolver
    {
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            CallCount++;
            return handler(host, cancellationToken);
        }
    }

    private sealed class RecordingTransport(Func<WebhookTransportRequest, CancellationToken, Task<WebhookTransportResponse>> handler)
        : IWebhookTransport
    {
        public int CallCount { get; private set; }
        public WebhookTransportRequest? LastRequest { get; private set; }

        public Task<WebhookTransportResponse> SendAsync(WebhookTransportRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            LastRequest = request;
            return handler(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Dispatch_Allowlisted_Https_Destination_Pins_Public_Ip_And_Sends_Signed_Headers()
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"], TimeSpan.FromSeconds(2));
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = 202,
                ConnectedAddress = RoutablePublicIp
            }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport, new FixedTimeProvider(FixedNow));

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.True(result.IsDelivered);
        Assert.Equal(WebhookDispatchStatus.Delivered, result.Status);
        Assert.Equal(WebhookDispatchBlockReason.None, result.BlockReason);
        Assert.Equal(202, result.StatusCode);
        Assert.Equal(1, dns.CallCount);
        Assert.Equal(1, transport.CallCount);
        Assert.NotNull(transport.LastRequest);
        Assert.Equal([RoutablePublicIp], transport.LastRequest!.PinnedAddresses);
        Assert.Equal("evt_dispatch_01", transport.LastRequest.Headers[WebhookSignatureHeaders.EventId]);
        Assert.Equal(FixedNow.ToUnixTimeSeconds().ToString(), transport.LastRequest.Headers[WebhookSignatureHeaders.Timestamp]);
        Assert.StartsWith("v1=", transport.LastRequest.Headers[WebhookSignatureHeaders.Signature], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Dispatch_Allowlisted_Public_Ipv6_Succeeds()
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"], TimeSpan.FromSeconds(2));
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIpv6]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = 200,
                ConnectedAddress = RoutablePublicIpv6
            }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport, new FixedTimeProvider(FixedNow));

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.True(result.IsDelivered);
        Assert.Equal(200, result.StatusCode);
    }

    [Theory]
    [InlineData("http://hooks.example.test/v1/events", WebhookDispatchBlockReason.InsecureScheme)]
    [InlineData("https://user:secret@hooks.example.test/v1/events", WebhookDispatchBlockReason.UserInfoNotAllowed)]
    [InlineData("https://hooks.example.test/v1/events#frag", WebhookDispatchBlockReason.InvalidDestination)]
    [InlineData("https://unlisted.example.test/v1/events", WebhookDispatchBlockReason.HostNotAllowlisted)]
    [InlineData("https://hooks.example.test:8443/v1/events", WebhookDispatchBlockReason.PortNotAllowed)]
    public async Task Dispatch_Blocks_Disallowed_Destinations_Before_Dns_Or_Transport(
        string url,
        WebhookDispatchBlockReason expectedReason)
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"]);
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse { StatusCode = 200 }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport);

        WebhookDispatchResult result = await dispatcher.DispatchAsync(new Uri(url), SampleWebhookEvent());

        Assert.Equal(WebhookDispatchStatus.Blocked, result.Status);
        Assert.Equal(expectedReason, result.BlockReason);
        Assert.Equal(0, dns.CallCount);
        Assert.Equal(0, transport.CallCount);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.4.10")]
    [InlineData("192.168.1.25")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:169.254.169.254")]
    public async Task Dispatch_Blocks_Private_Loopback_And_Metadata_Addresses_From_Dns(string resolvedIp)
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"]);
        var dns = new StubDnsResolver((_, _) =>
            Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp, IPAddress.Parse(resolvedIp)]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse { StatusCode = 200 }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport);

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.Equal(WebhookDispatchStatus.Blocked, result.Status);
        Assert.Equal(WebhookDispatchBlockReason.PrivateAddressBlocked, result.BlockReason);
        Assert.Equal(1, dns.CallCount);
        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task Dispatch_Blocks_Dns_Rebinding_When_Transport_Connects_To_Unpinned_Or_Private_Address()
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"]);
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = 200,
                ConnectedAddress = IPAddress.Parse("127.0.0.1")
            }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport);

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.Equal(WebhookDispatchStatus.Blocked, result.Status);
        Assert.Equal(WebhookDispatchBlockReason.DnsRebindingDetected, result.BlockReason);
    }

    [Fact]
    public async Task Dispatch_Blocks_Http_Redirects_Without_Following()
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"]);
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp]));
        var transport = new RecordingTransport((_, _) =>
            Task.FromResult(new WebhookTransportResponse
            {
                StatusCode = 302,
                RedirectLocation = new Uri("https://169.254.169.254/latest/meta-data/"),
                ConnectedAddress = RoutablePublicIp
            }));

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport);

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.Equal(WebhookDispatchStatus.Blocked, result.Status);
        Assert.Equal(WebhookDispatchBlockReason.RedirectBlocked, result.BlockReason);
        Assert.Equal(302, result.StatusCode);
        Assert.Equal(1, transport.CallCount);
    }

    [Fact]
    public async Task Dispatch_Enforces_Bounded_Timeout_On_Hung_Transport()
    {
        var options = new WebhookDispatchOptions(["hooks.example.test"], timeout: TimeSpan.FromMilliseconds(50));
        var dns = new StubDnsResolver((_, _) => Task.FromResult<IReadOnlyList<IPAddress>>([RoutablePublicIp]));
        var transport = new RecordingTransport(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new WebhookTransportResponse { StatusCode = 200 };
        });

        var dispatcher = new WebhookDispatcher(options, CreateSigner(), dns, transport);

        WebhookDispatchResult result = await dispatcher.DispatchAsync(
            new Uri("https://hooks.example.test/v1/events"),
            SampleWebhookEvent());

        Assert.Equal(WebhookDispatchStatus.TimedOut, result.Status);
        Assert.False(result.IsDelivered);
    }

    [Fact]
    public void Options_Reject_Unbounded_Or_NonPositive_Timeout_And_Empty_Allowlist()
    {
        Assert.Throws<ArgumentException>(() => new WebhookDispatchOptions([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebhookDispatchOptions(["hooks.example.test"], TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WebhookDispatchOptions(["hooks.example.test"], TimeSpan.FromSeconds(31)));
    }
}
