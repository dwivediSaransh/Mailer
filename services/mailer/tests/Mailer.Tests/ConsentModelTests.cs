using System;
using System.Collections.Generic;
using Mailer.Domain.Consent;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for consent and preference history modeling:
/// version, source, scope, and withdrawal are recorded; purchased/scraped lists are rejected;
/// and missing, unrecorded, or withdrawn consent defaults to denied.
/// </summary>
public sealed class ConsentModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 10, 0, 0, TimeSpan.Zero);
    private static readonly Scope PrimaryScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("portal"),
        StreamId.Create("marketing"));
    private static readonly Scope OtherScope = Scope.Create(
        TenantId.Create("acme"),
        AppId.Create("portal"),
        StreamId.Create("transactional"));

    [Fact]
    public void Default_And_Missing_Consent_Are_Denied()
    {
        Assert.False(ConsentRecord.IsDeliveryAllowed(null, PrimaryScope));

        var deniedByDefault = new ConsentRecord[] { }.Length == 0
            ? ConsentRecord.IsDeliveryAllowed(null, PrimaryScope)
            : true;
        Assert.False(deniedByDefault);

        var granted = ConsentRecord.Grant(
            PrimaryScope,
            "User@Example.Invalid",
            "newsletter",
            1,
            ConsentSourceKind.DoubleOptIn,
            "web-signup-form",
            Now);

        Assert.True(ConsentRecord.IsDeliveryAllowed(granted, PrimaryScope));
        Assert.False(ConsentRecord.IsDeliveryAllowed(granted, OtherScope));
        Assert.False(ConsentRecord.IsDeliveryAllowed(granted, default));
        Assert.Equal("user@example.invalid", granted.Recipient);
        Assert.Equal(ConsentStatus.Granted, granted.Status);
    }

    [Theory]
    [InlineData(ConsentSourceKind.Unknown, "unknown-import")]
    [InlineData(ConsentSourceKind.PurchasedList, "vendor-csv-2026")]
    [InlineData(ConsentSourceKind.ScrapedList, "web-crawler-batch")]
    public void Purchased_Scraped_And_Unknown_Sources_Are_Rejected(ConsentSourceKind sourceKind, string sourceRef)
    {
        Assert.Throws<ArgumentException>(() => ConsentRecord.Grant(
            PrimaryScope,
            "buyer@example.invalid",
            "newsletter",
            1,
            sourceKind,
            sourceRef,
            Now));

        Assert.Throws<ArgumentException>(() => PreferenceVersion.CreateInitial(
            PrimaryScope,
            "buyer@example.invalid",
            sourceKind,
            sourceRef,
            new Dictionary<string, bool> { ["newsletter"] = true },
            Now));
    }

    [Theory]
    [InlineData("purchased-list-q4")]
    [InlineData("Scraped_Emails_2026")]
    public void Prohibited_Source_Reference_Text_Is_Rejected(string sourceReference)
    {
        Assert.Throws<ArgumentException>(() => ConsentRecord.Grant(
            PrimaryScope,
            "buyer@example.invalid",
            "newsletter",
            1,
            ConsentSourceKind.ApiOptIn,
            sourceReference,
            Now));
    }

    [Fact]
    public void Withdrawal_Records_Version_Source_Reason_And_Denies_Future_Delivery()
    {
        var granted = ConsentRecord.Grant(
            PrimaryScope,
            "buyer@example.invalid",
            "product-updates",
            1,
            ConsentSourceKind.ExplicitOptIn,
            "signup-modal",
            Now);

        var withdrawn = granted.Withdraw(
            "unsubscribe-link",
            "User clicked one-click unsubscribe",
            Now.AddHours(2));

        Assert.True(granted.IsEffective);
        Assert.Equal(1, granted.Version);

        Assert.False(withdrawn.IsEffective);
        Assert.False(ConsentRecord.IsDeliveryAllowed(withdrawn, PrimaryScope));
        Assert.Equal(2, withdrawn.Version);
        Assert.Equal(ConsentStatus.Withdrawn, withdrawn.Status);
        Assert.Equal("unsubscribe-link", withdrawn.WithdrawalSource);
        Assert.Equal("User clicked one-click unsubscribe", withdrawn.WithdrawalReason);
        Assert.Equal(Now.AddHours(2), withdrawn.WithdrawnAt);

        Assert.Throws<InvalidOperationException>(() =>
            withdrawn.Withdraw("api", "duplicate", Now.AddHours(3)));
    }

    [Fact]
    public void Preference_History_Tracks_Versions_Defaults_Unlisted_To_Denied_And_Supports_Withdrawal()
    {
        var v1 = PreferenceVersion.CreateInitial(
            PrimaryScope,
            "member@example.invalid",
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v1",
            new Dictionary<string, bool> { ["newsletter"] = true },
            Now);

        Assert.True(v1.IsCategoryAllowed(PrimaryScope, "newsletter"));
        Assert.False(v1.IsCategoryAllowed(PrimaryScope, "promotions"));
        Assert.False(v1.IsCategoryAllowed(OtherScope, "newsletter"));

        var v2 = v1.Update(
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v2",
            new Dictionary<string, bool> { ["newsletter"] = true, ["promotions"] = true },
            Now.AddMinutes(30));

        Assert.Equal(2, v2.Version);
        Assert.Equal(v1.Id, v2.PreviousVersionId);
        Assert.True(v2.IsCategoryAllowed(PrimaryScope, "promotions"));
        Assert.False(v1.IsCategoryAllowed(PrimaryScope, "promotions"));

        var v3 = v2.WithdrawAll("api-opt-out", "Account closed", Now.AddHours(1));

        Assert.Equal(3, v3.Version);
        Assert.Equal(v2.Id, v3.PreviousVersionId);
        Assert.True(v3.IsWithdrawn);
        Assert.Equal("api-opt-out", v3.WithdrawalSource);
        Assert.Equal("Account closed", v3.WithdrawalReason);
        Assert.False(v3.IsCategoryAllowed(PrimaryScope, "newsletter"));
        Assert.False(v3.IsCategoryAllowed(PrimaryScope, "promotions"));

        Assert.True(PreferenceVersion.IsValidHistoryChain(new[] { v1, v2, v3 }));
        Assert.False(PreferenceVersion.IsValidHistoryChain(new[] { v1, v3 }));
    }

    [Fact]
    public void Stale_Update_Before_Or_At_Withdrawal_Is_Rejected_While_Future_Reconsent_Is_Allowed()
    {
        var t0 = Now;
        var t1 = Now.AddMinutes(30);
        var t2 = Now.AddHours(1);
        var t3 = Now.AddHours(2);

        var initial = PreferenceVersion.CreateInitial(
            PrimaryScope,
            "member@example.invalid",
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v1",
            new Dictionary<string, bool> { ["newsletter"] = true },
            t0);

        var withdrawn = initial.WithdrawAll("unsubscribe-link", "Opted out", t2);

        Assert.Throws<ArgumentException>(() => withdrawn.Update(
            ConsentSourceKind.PreferenceCenter,
            "stale-update",
            new Dictionary<string, bool> { ["newsletter"] = true },
            t1));

        Assert.Throws<ArgumentException>(() => withdrawn.Update(
            ConsentSourceKind.PreferenceCenter,
            "same-instant-update",
            new Dictionary<string, bool> { ["newsletter"] = true },
            t2));

        var reconsented = withdrawn.Update(
            ConsentSourceKind.DoubleOptIn,
            "prefs-ui-reoptin",
            new Dictionary<string, bool> { ["newsletter"] = true },
            t3);

        Assert.False(reconsented.IsWithdrawn);
        Assert.True(reconsented.IsCategoryAllowed(PrimaryScope, "newsletter"));
        Assert.True(PreferenceVersion.IsValidHistoryChain(new[] { initial, withdrawn, reconsented }));

        var outOfOrderUpdate = initial.Update(
            ConsentSourceKind.PreferenceCenter,
            "out-of-order",
            new Dictionary<string, bool> { ["newsletter"] = true },
            t1);
        Assert.False(PreferenceVersion.IsValidHistoryChain(new[] { withdrawn, outOfOrderUpdate }));
    }

    [Fact]
    public void Duplicate_Or_Conflicting_Category_Aliases_Are_Rejected()
    {
        var conflicting = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["newsletter"] = false,
            [" NEWSLETTER "] = true
        };

        Assert.Throws<ArgumentException>(() => PreferenceVersion.CreateInitial(
            PrimaryScope,
            "member@example.invalid",
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v1",
            conflicting,
            Now));

        var valid = PreferenceVersion.CreateInitial(
            PrimaryScope,
            "member@example.invalid",
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v1",
            new Dictionary<string, bool> { ["newsletter"] = false },
            Now);

        Assert.Throws<ArgumentException>(() => valid.Update(
            ConsentSourceKind.PreferenceCenter,
            "prefs-ui-v2",
            conflicting,
            Now.AddMinutes(10)));
    }
}
