using System;
using System.Linq;
using System.Threading.Tasks;
using Mailer.Application.Billing;
using Mailer.Domain.Billing;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Xunit;

namespace Mailer.Tests;

public sealed class BillingReconciliationTests(IntakeMigrationFixture fixture) : IClassFixture<IntakeMigrationFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);
    private static readonly Scope Owner = BillingScope("acme");
    private static readonly Scope Other = BillingScope("globex");

    [Fact]
    public void ProjectionUsesPinnedPricesAndDeduplicatesMeasuredRecipients()
    {
        var meter = new OverageMeter(Owner, 500);
        var first = Charge(meter, Fact(Owner, "first"), "version-1", 37);
        var second = Charge(meter, Fact(Owner, "second"), "version-2", 71);
        var result = InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 2, 108, new[] { first, second, first });

        Assert.True(result.IsMatched);
        Assert.Equal(2, result.Units);
        Assert.Equal(108, result.GrossMicros);
        Assert.Equal(new[] { "version-1", "version-2" }, result.Charges.Select(charge => charge.Price.Version));
        Assert.Equal(InvoiceReconciliationStatus.Mismatch,
            InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 2, 109, new[] { first, second }).Status);
    }

    [Fact]
    public void ForeignOutOfWindowConflictingAndOverflowChargesNeverMatch()
    {
        var one = Fact(Owner, "first");
        var good = Charge(new OverageMeter(Owner, 10), one, "same", 10);
        var conflicting = Charge(new OverageMeter(Owner, 10), one, "same", 9);
        var foreign = Charge(new OverageMeter(Other, 10), Fact(Other, "first"), "same", 10);
        var later = Charge(new OverageMeter(Owner, 10), Fact(Owner, "late", Start.AddDays(1)), "same", 10);
        var max = Charge(new OverageMeter(Owner, long.MaxValue), Fact(Owner, "maximum"), "max", long.MaxValue);

        Assert.Equal(InvoiceReconciliationStatus.InvalidCharge,
            InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 1, 10, new[] { foreign }).Status);
        Assert.Equal(InvoiceReconciliationStatus.InvalidCharge,
            InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 1, 10, new[] { later }).Status);
        Assert.Equal(InvoiceReconciliationStatus.ConflictingCharge,
            InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 1, 10, new[] { good, conflicting }).Status);
        Assert.Equal(InvoiceReconciliationStatus.AmountOverflow,
            InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 2, long.MaxValue, new[] { max, good }).Status);
    }

    [Fact]
    public async Task PostgreSqlInvoiceMatchesMeasuredUsageAndRefundsAreScopedAuditedAndBounded()
    {
        await fixture.ResetAsync();
        await fixture.ExecuteAsync(fixture.ReadMigration("012_usage.sql"));
        await fixture.ExecuteAsync(fixture.ReadMigration("016_billing.sql"));
        await using var context = fixture.CreateContext();
        var usageStore = new UsageStore(context);
        var first = Fact(Owner, "first");
        var second = Fact(Owner, "second");
        var foreign = Fact(Other, "first");
        Assert.True((await usageStore.RecordAsync(first, Start.AddHours(1))).IsRecorded);
        Assert.True((await usageStore.RecordAsync(second, Start.AddHours(1))).IsRecorded);
        Assert.True((await usageStore.RecordAsync(foreign, Start.AddHours(1))).IsRecorded);

        var meter = new OverageMeter(Owner, 120);
        var firstCharge = Charge(meter, first, "original", 40);
        var secondCharge = Charge(meter, second, "renewed", 80);
        var projection = InvoiceReconciler.Compare(Owner, Start, Start.AddDays(1), 2, 120, new[] { firstCharge, secondCharge });
        Assert.True(projection.IsMatched);
        var invoice = new BillingInvoiceRequest(Guid.NewGuid(), Owner, Start, Start.AddDays(1), projection.Units,
            projection.GrossMicros, Start.AddDays(1), projection.Charges);

        var store = new BillingStore(context);
        Assert.False(await store.RecordInvoiceAsync(invoice with { GrossMicros = 121 }));
        Assert.False(await store.RecordInvoiceAsync(invoice with
        {
            Charges = new[] { firstCharge, Charge(new OverageMeter(Other, 80), foreign, "renewed", 80) }
        }));

        UsageFact[] inconsistent =
        [
            UsageFact.Create(first.Id, Owner, first.SourceNamespace, "different-event", first.RecipientKey,
                first.Category, first.PayloadDigest, first.OccurredAt),
            UsageFact.Create(first.Id, Owner, first.SourceNamespace, first.SourceEventId, first.RecipientKey,
                first.Category, "different-digest", first.OccurredAt),
            UsageFact.Create(first.Id, Owner, first.SourceNamespace, first.SourceEventId, first.RecipientKey,
                first.Category, first.PayloadDigest, first.OccurredAt.AddMinutes(1))
        ];
        foreach (var substitute in inconsistent)
            Assert.False(await store.RecordInvoiceAsync(invoice with
            {
                Charges = new[] { Charge(new OverageMeter(Owner, 40), substitute, "original", 40), secondCharge }
            }));

        Assert.Null(await store.GetInvoiceAsync(Owner, invoice.Id));
        Assert.True(await store.RecordInvoiceAsync(invoice));
        Assert.False(await store.RecordInvoiceAsync(invoice));
        Assert.False(await store.RecordInvoiceAsync(invoice with { Id = Guid.NewGuid(), To = Start.AddDays(2) }));
        Assert.Equal(1, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_billing_invoices;"));
        Assert.Equal(2, await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_billing_invoice_lines;"));
        Assert.Equal(new BillingInvoiceSummary(2, 120, 0), await store.GetInvoiceAsync(Owner, invoice.Id));
        Assert.Null(await store.GetInvoiceAsync(Other, invoice.Id));

        var refund = new BillingRefund(Guid.NewGuid(), invoice.Id, Owner, 30, "fixture-operator", "Approved duplicate credit", Start.AddDays(2));
        Assert.Equal(BillingRefundStatus.Rejected, await store.RecordRefundAsync(refund with { Scope = Other }));
        Assert.Equal(BillingRefundStatus.Recorded, await store.RecordRefundAsync(refund));
        Assert.Equal(BillingRefundStatus.AlreadyRecorded, await store.RecordRefundAsync(refund));
        Assert.Equal(BillingRefundStatus.Rejected, await store.RecordRefundAsync(refund with { AmountMicros = 31 }));

        var results = await Task.WhenAll(store.RecordRefundAsync(refund with { Id = Guid.NewGuid(), AmountMicros = 60 }),
            store.RecordRefundAsync(refund with { Id = Guid.NewGuid(), AmountMicros = 60 }));
        Assert.Single(results, status => status == BillingRefundStatus.Recorded);
        Assert.Single(results, status => status == BillingRefundStatus.Rejected);
        var summary = Assert.IsType<BillingInvoiceSummary>(await store.GetInvoiceAsync(Owner, invoice.Id));
        Assert.Equal(90, summary.RefundedMicros);
        Assert.Equal(30, summary.NetMicros);
        Assert.Equal(2, await fixture.ScalarAsync<long>("""
            SELECT count(*) FROM mailer_billing_refunds WHERE actor = 'fixture-operator' AND reason = 'Approved duplicate credit';
            """));
    }

    private static Scope BillingScope(string tenant) => Scope.Create(TenantId.Create(tenant),
        AppId.Create("billing"), StreamId.Create("transactional"));

    private static UsageFact Fact(Scope scope, string eventId, DateTimeOffset? occurredAt = null) =>
        UsageFact.Create(Guid.NewGuid(), scope, "fixture-usage", eventId, "opaque-recipient", UsageCategory.Accepted,
            "fixture-digest", occurredAt ?? Start);

    private static UsageCharge Charge(OverageMeter meter, UsageFact usage, string version, long micros) =>
        Assert.IsType<UsageCharge>(meter.Apply(usage, new PriceVersion(version, micros)).Charge);
}
