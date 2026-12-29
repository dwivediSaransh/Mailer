using System;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Domain.Billing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Xunit;

namespace Mailer.Tests;

public sealed class MeteringModelTests
{
    private static readonly Scope ScopeA = Scope.Create(
        TenantId.Create("tenant_a"), AppId.Create("app"), StreamId.Create("notifications"));

    private static UsageFact Fact(string recipient = "recipient1", string source = "intake",
        string eventId = "event1", string digest = "digest1", UsageCategory category = UsageCategory.Accepted,
        Scope? scope = null) =>
        UsageFact.Create(Guid.NewGuid(), scope ?? ScopeA, source, eventId, recipient, category,
            digest, DateTimeOffset.UnixEpoch);

    [Fact]
    public void ReplayAfterRepricingReturnsOriginalChargeWithoutConsumingCap()
    {
        var meter = new OverageMeter(ScopeA, 10);
        var first = meter.Apply(Fact(), new PriceVersion("v1", 4));
        var replay = meter.Apply(Fact(), new PriceVersion("v2", 6));
        var next = meter.Apply(Fact("recipient2"), new PriceVersion("v2", 6));

        Assert.Equal(ChargeDecision.Applied, first.Decision);
        Assert.Equal(ChargeDecision.Duplicate, replay.Decision);
        Assert.Same(first.Charge, replay.Charge);
        Assert.Equal("v1", replay.Charge!.Price.Version);
        Assert.Equal(4, replay.Charge.Price.UnitPriceMicros);
        Assert.Equal(ChargeDecision.Applied, next.Decision);
        Assert.Equal("v2", next.Charge!.Price.Version);
        Assert.Equal(10, meter.TotalMicros);
    }

    [Fact]
    public void NamespaceEventAndRecipientEachDistinguishUsage()
    {
        var meter = new OverageMeter(ScopeA, 12);
        var price = new PriceVersion("v1", 3);
        foreach (var fact in new[] { Fact(), Fact(source: "import"), Fact(eventId: "event2"), Fact("recipient2") })
        {
            Assert.Equal(ChargeDecision.Applied, meter.Apply(fact, price).Decision);
        }
        Assert.Equal(12, meter.TotalMicros);
    }

    [Fact]
    public void ConflictingUsageAndReusedVersionCannotRewriteCharge()
    {
        var meter = new OverageMeter(ScopeA, 10);
        var price = new PriceVersion("v1", 3);
        var first = meter.Apply(Fact(), price);
        Assert.Equal(ChargeDecision.Conflict, meter.Apply(Fact(digest: "different"), price).Decision);
        Assert.Equal(ChargeDecision.Conflict, meter.Apply(Fact(category: UsageCategory.Rejected), price).Decision);
        Assert.Equal(ChargeDecision.Conflict, meter.Apply(Fact("recipient2"), new PriceVersion("v1", 2)).Decision);
        Assert.Equal(3, meter.TotalMicros);
        Assert.Same(first.Charge, meter.Apply(Fact(), price).Charge);
    }

    [Theory]
    [InlineData(UsageCategory.Rejected)]
    [InlineData(UsageCategory.Suppressed)]
    public void NonBillableFactsAndForeignScopesCannotConsumeAllowance(UsageCategory category)
    {
        var meter = new OverageMeter(ScopeA, 1);
        var price = new PriceVersion("v1", 1);
        var foreign = Scope.Create(TenantId.Create("tenant_b"), ScopeA.App, ScopeA.Stream);
        Assert.Throws<ArgumentException>(() => meter.Apply(Fact(scope: foreign), price));
        Assert.Equal(ChargeDecision.NotBillable, meter.Apply(Fact(category: category), price).Decision);
        Assert.Equal(0, meter.TotalMicros);
        Assert.Equal(ChargeDecision.Applied, new OverageMeter(foreign, 1).Apply(Fact(scope: foreign), price).Decision);
    }

    [Fact]
    public void RejectsEntireOverageWithoutOverflowOrConsumingTheRemainder()
    {
        var meter = new OverageMeter(ScopeA, long.MaxValue);
        meter.Apply(Fact(), new PriceVersion("high", long.MaxValue - 1));
        var denied = meter.Apply(Fact("recipient2"), new PriceVersion("excess", 2));
        Assert.Equal(ChargeDecision.CapExceeded, denied.Decision);
        Assert.Null(denied.Charge);
        Assert.Equal(ChargeDecision.Applied, meter.Apply(Fact("recipient3"), new PriceVersion("last", 1)).Decision);
        Assert.Equal(long.MaxValue, meter.TotalMicros);
    }

    [Fact]
    public void ConcurrentRetriesCannotDoubleChargeOrExceedTheCap()
    {
        var meter = new OverageMeter(ScopeA, 21);
        var price = new PriceVersion("v1", 3);
        var results = new ChargeDecision[120];
        Parallel.For(0, results.Length, i =>
            results[i] = meter.Apply(Fact("recipient" + (i % 10)), price).Decision);
        Assert.Equal(7, results.Count(x => x == ChargeDecision.Applied));
        Assert.Equal(77, results.Count(x => x == ChargeDecision.Duplicate));
        Assert.Equal(36, results.Count(x => x == ChargeDecision.CapExceeded));
        Assert.Equal(21, meter.TotalMicros);
    }

    [Fact]
    public void RejectsInvalidPricingAndHonorsZeroCap()
    {
        Assert.Throws<ArgumentException>(() => new PriceVersion(" ", 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PriceVersion("v1", -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OverageMeter(ScopeA, -1));
        Assert.Throws<ArgumentException>(() => new OverageMeter(default, 5));
        var meter = new OverageMeter(ScopeA, 0);
        Assert.Equal(ChargeDecision.CapExceeded, meter.Apply(Fact(), new PriceVersion("v1", 1)).Decision);
        Assert.Equal(0, meter.TotalMicros);
    }
}
