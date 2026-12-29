using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Webhooks;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

public sealed class CustomerWebhookRegistryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 19, 0, 0, TimeSpan.Zero);
    private static readonly Scope First = NewScope("first-customer", "notifications");
    private static readonly Scope OtherTenant = NewScope("second-customer", "notifications");
    private static readonly Scope OtherStream = NewScope("first-customer", "events");
    private static readonly Uri Destination = new("https://hooks.example.invalid/events");

    [Fact]
    public void RegistrationRequiresAnExactApprovedDestinationAndFullScope()
    {
        var registry = NewRegistry(new TestClock(Start));
        var key = Guid.NewGuid();
        Assert.Throws<InvalidOperationException>(() => registry.Register(OtherTenant, Destination, key));
        Assert.Throws<InvalidOperationException>(() => registry.Register(OtherStream, Destination, key));
        Assert.Throws<InvalidOperationException>(() => registry.Register(First, new Uri("https://hooks.example.invalid/other"), key));
        Assert.Throws<InvalidOperationException>(() => registry.Register(First, new Uri("https://hooks.example.invalid/events?mode=other"), key));

        var registered = registry.Register(First, Destination, key);
        Assert.Equal(First, registered.Scope);
        Assert.Equal(Destination, registered.Destination);
        Assert.Equal(new[] { key }, registry.GetVerificationKeyIds(First, registered.Id));
        Assert.Throws<InvalidOperationException>(() => registry.Register(First, Destination, Guid.NewGuid()));
        Assert.Throws<KeyNotFoundException>(() => registry.GetVerificationKeyIds(OtherTenant, registered.Id));
    }

    [Theory]
    [InlineData("http://hooks.example.invalid/events")]
    [InlineData("https://localhost/events")]
    [InlineData("https://127.0.0.1/events")]
    [InlineData("https://office.local/events")]
    [InlineData("https://hooks.example.invalid:8443/events")]
    [InlineData("https://hooks.example.invalid/events#fragment")]
    public void UnsafeDestinationsCannotEnterEvenTheTrustedAllowlist(string destination)
    {
        Assert.Throws<ArgumentException>(() => new CustomerWebhookRegistry(
            new[] { new CustomerWebhookDestination(First, new Uri(destination)) }, new TestClock(Start)));
    }

    [Fact]
    public void RotationAllowsOnlyOnePreviousKeyForTheBoundedWindow()
    {
        var clock = new TestClock(Start);
        var registry = NewRegistry(clock);
        var initial = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var endpoint = registry.Register(First, Destination, initial);

        Assert.Throws<KeyNotFoundException>(() => registry.Rotate(OtherStream, endpoint.Id, replacement));
        Assert.Throws<ArgumentException>(() => registry.Rotate(First, endpoint.Id, initial));
        Assert.Equal(replacement, registry.Rotate(First, endpoint.Id, replacement).SigningKeyId);
        Assert.Equal(new[] { replacement, initial }, registry.GetVerificationKeyIds(First, endpoint.Id));
        Assert.Throws<InvalidOperationException>(() => registry.Rotate(First, endpoint.Id, Guid.NewGuid()));

        clock.Now = Start.Add(WebhookSigningOptions.DefaultMaxReplayAge);
        Assert.Equal(new[] { replacement }, registry.GetVerificationKeyIds(First, endpoint.Id));
        Assert.Throws<ArgumentException>(() => registry.Rotate(First, endpoint.Id, initial));
        var next = Guid.NewGuid();
        registry.Rotate(First, endpoint.Id, next);
        Assert.Equal(new[] { next, replacement }, registry.GetVerificationKeyIds(First, endpoint.Id));
    }

    [Fact]
    public void ReplayRequiresMatchingDeadLetterAndCannotExceedTheCustomerWindow()
    {
        var clock = new TestClock(Start.AddHours(1));
        var registry = NewRegistry(clock);
        var endpoint = registry.Register(First, Destination, Guid.NewGuid());
        var replay = NewReplay(endpoint);

        Assert.Throws<KeyNotFoundException>(() => registry.ReserveReplay(OtherTenant, endpoint.Id, replay));
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay with { Scope = OtherTenant }).IsAllowed);
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay with { EndpointId = Guid.NewGuid() }).IsAllowed);
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay with { DeadLetterReason = WebhookDeadLetterReason.SsrfBlocked }).IsAllowed);
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay with
        {
            Authorization = replay.Authorization with { ReplayAuthorized = false }
        }).IsAllowed);

        var accepted = registry.ReserveReplay(First, endpoint.Id, replay);
        Assert.True(accepted.IsAllowed);
        Assert.Equal(Start.Add(WebhookRetryOptions.Default.ReplayWindow), accepted.ReplayExpiresAt);
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay).IsAllowed);

        clock.Now = Start.Add(WebhookRetryOptions.Default.ReplayWindow);
        Assert.False(registry.ReserveReplay(First, endpoint.Id, replay with { DeliveryId = Guid.NewGuid() }).IsAllowed);
    }

    [Fact]
    public async Task ConcurrentReplayRequestsReserveExactlyOnce()
    {
        var registry = NewRegistry(new TestClock(Start));
        var endpoint = registry.Register(First, Destination, Guid.NewGuid());
        var replay = NewReplay(endpoint);

        var decisions = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => registry.ReserveReplay(First, endpoint.Id, replay))));

        Assert.Single(decisions, result => result.IsAllowed);
    }

    private static CustomerWebhookReplay NewReplay(CustomerWebhookRegistration endpoint) => new(
        endpoint.Scope, endpoint.Id, Guid.NewGuid(), WebhookDeadLetterReason.RetryBudgetExhausted,
        Start, Start.AddDays(7), new WebhookReplayRequest(true, "customer-owner", "Retry after endpoint recovery"));

    private static CustomerWebhookRegistry NewRegistry(TimeProvider clock) =>
        new(new[] { new CustomerWebhookDestination(First, Destination) }, clock);

    private static Scope NewScope(string tenant, string stream) =>
        Scope.Create(TenantId.Create(tenant), AppId.Create("invoices"), StreamId.Create(stream));

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
