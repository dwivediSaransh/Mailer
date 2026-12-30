using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Application.Domains;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0161: domain challenge pending/verified/failed states, token ownership,
/// DNS drift disabling routes, and private DNS resolver mock usage with synthetic .invalid domains.
/// </summary>
public sealed class DomainVerificationTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static Scope MakeScope(string tenant = "tenant_alpha", string app = "app_core", string stream = "tx") =>
        Scope.Create(TenantId.Create(tenant), AppId.Create(app), StreamId.Create(stream));

    private static RouteVersion MakeVerifiedRoute(
        Scope scope,
        string routeId = "route-alpha-r1")
    {
        var identity = SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dns-dkim");
        return RouteVersion.Create(
            RouteVersionId.Create(routeId),
            scope,
            identity,
            "ses-v2",
            "ses-region-1",
            "vault/alpha/ses",
            "ses/alpha",
            RouteLimits.Create(50, 1024 * 1024),
            RouteVerificationState.Verified,
            isEnabled: true);
    }

    [Fact]
    public void Challenge_Starts_Pending_And_Transitions_Through_Verified_And_Failed()
    {
        var scope = MakeScope();
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var pending = DomainChallenge.CreatePending(
            id,
            scope,
            " Mail.Alpha.INVALID. ",
            "mailer-verify-alpha-0001",
            BaseTime);

        Assert.Equal(DomainVerificationStatus.Pending, pending.Status);
        Assert.False(pending.IsVerified);
        Assert.Equal("mail.alpha.invalid", pending.Domain);
        Assert.Equal("_mailer-challenge.mail.alpha.invalid", pending.ChallengeRecordName);
        Assert.Null(pending.VerifiedAt);
        Assert.Null(pending.FailureReason);

        var verified = pending.MarkVerified(BaseTime.AddMinutes(5));
        Assert.Equal(DomainVerificationStatus.Verified, verified.Status);
        Assert.True(verified.IsVerified);
        Assert.Equal(BaseTime.AddMinutes(5), verified.VerifiedAt);
        Assert.Equal(BaseTime.AddMinutes(5), verified.LastCheckedAt);
        Assert.Null(verified.FailureReason);

        var failed = verified.MarkFailed(BaseTime.AddMinutes(10), "dns_drift_txt_record_missing");
        Assert.Equal(DomainVerificationStatus.Failed, failed.Status);
        Assert.False(failed.IsVerified);
        Assert.Null(failed.VerifiedAt);
        Assert.Equal(BaseTime.AddMinutes(10), failed.LastCheckedAt);
        Assert.Equal("dns_drift_txt_record_missing", failed.FailureReason);
    }

    [Fact]
    public void Challenge_Rejects_Invalid_Domain_Token_Or_Default_Scope()
    {
        var scope = MakeScope();
        var id = Guid.Parse("22222222-2222-2222-2222-222222222222");

        Assert.Throws<ArgumentException>(() =>
            DomainChallenge.CreatePending(id, default, "mail.alpha.invalid", "mailer-verify-alpha-0001", BaseTime));

        Assert.Throws<ArgumentException>(() =>
            DomainChallenge.CreatePending(id, scope, "singlelabel", "mailer-verify-alpha-0001", BaseTime));

        Assert.Throws<ArgumentException>(() =>
            DomainChallenge.CreatePending(id, scope, "mail.alpha.invalid", "short-token", BaseTime));

        Assert.Throws<ArgumentException>(() =>
            DomainChallenge.CreatePending(id, scope, "mail.alpha.invalid", "token with spaces 1234", BaseTime));
    }

    [Fact]
    public async Task VerifyAsync_Transitions_Pending_To_Verified_With_Private_Dns_Mock()
    {
        var clock = new TestClock(BaseTime);
        var dns = new FakeDnsTxtResolver();
        var service = new DomainVerificationService(dns, clock);
        var scope = MakeScope();
        var token = "mailer-verify-alpha-0002";

        var challenge = service.IssueChallenge(
            Guid.Parse("33333333-3333-3333-3333-333333333333"),
            scope,
            "mail.alpha.invalid",
            token);

        dns.SetTxtRecords(challenge.ChallengeRecordName, token);

        clock.Advance(TimeSpan.FromMinutes(2));
        var outcome = await service.VerifyRegisteredAsync(challenge.Id);

        Assert.Equal(DomainVerificationStatus.Pending, outcome.PreviousStatus);
        Assert.Equal(DomainVerificationStatus.Verified, outcome.Challenge.Status);
        Assert.False(outcome.DriftDetected);
        Assert.False(outcome.RouteDisabled);
        Assert.Equal(clock.GetUtcNow(), outcome.Challenge.VerifiedAt);
    }

    [Fact]
    public async Task VerifyAsync_Transitions_Pending_To_Failed_When_Txt_Record_Is_Missing()
    {
        var clock = new TestClock(BaseTime);
        var dns = new FakeDnsTxtResolver();
        var service = new DomainVerificationService(dns, clock);
        var scope = MakeScope();

        var challenge = service.IssueChallenge(
            Guid.Parse("44444444-4444-4444-4444-444444444444"),
            scope,
            "mail.alpha.invalid",
            "mailer-verify-alpha-0003");

        var outcome = await service.VerifyRegisteredAsync(challenge.Id);

        Assert.Equal(DomainVerificationStatus.Pending, outcome.PreviousStatus);
        Assert.Equal(DomainVerificationStatus.Failed, outcome.Challenge.Status);
        Assert.Equal("dns_txt_record_missing", outcome.Challenge.FailureReason);
        Assert.False(outcome.DriftDetected);
        Assert.False(outcome.RouteDisabled);
    }

    [Fact]
    public async Task Token_Ownership_Prevents_Cross_Scope_And_Cross_Domain_Verification()
    {
        var clock = new TestClock(BaseTime);
        var dns = new FakeDnsTxtResolver();
        var service = new DomainVerificationService(dns, clock);

        var scopeA = MakeScope("tenant_alpha");
        var scopeB = MakeScope("tenant_beta");
        var tokenA = "mailer-verify-owner-alpha-1";
        var tokenB = "mailer-verify-owner-beta-2";

        var challengeA = service.IssueChallenge(
            Guid.Parse("55555555-5555-5555-5555-555555555555"),
            scopeA,
            "mail.alpha.invalid",
            tokenA);

        var challengeB = service.IssueChallenge(
            Guid.Parse("66666666-6666-6666-6666-666666666666"),
            scopeB,
            "mail.beta.invalid",
            tokenB);

        Assert.True(challengeA.OwnsToken(scopeA, "mail.alpha.invalid", tokenA));
        Assert.False(challengeA.OwnsToken(scopeB, "mail.alpha.invalid", tokenA));
        Assert.False(challengeA.OwnsToken(scopeA, "mail.beta.invalid", tokenA));

        // Reusing tokenA for a different scope or domain is rejected.
        Assert.Throws<InvalidOperationException>(() =>
            service.IssueChallenge(
                Guid.Parse("77777777-7777-7777-7777-777777777777"),
                scopeB,
                "mail.beta.invalid",
                tokenA));

        // Publishing scopeA's token under scopeB's domain fails with ownership mismatch.
        dns.SetTxtRecords(challengeB.ChallengeRecordName, tokenA);
        var outcomeB = await service.VerifyRegisteredAsync(challengeB.Id);

        Assert.Equal(DomainVerificationStatus.Failed, outcomeB.Challenge.Status);
        Assert.Equal("token_ownership_mismatch", outcomeB.Challenge.FailureReason);
    }

    [Fact]
    public async Task Dns_Drift_After_Verification_Fails_Challenge_And_Disables_Bound_Route()
    {
        var clock = new TestClock(BaseTime);
        var dns = new FakeDnsTxtResolver();
        var service = new DomainVerificationService(dns, clock);
        var scope = MakeScope();
        var token = "mailer-verify-drift-0001";

        var challenge = service.IssueChallenge(
            Guid.Parse("88888888-8888-8888-8888-888888888888"),
            scope,
            "mail.alpha.invalid",
            token);

        var route = MakeVerifiedRoute(scope);
        service.BindRoute(challenge.Id, route);

        dns.SetTxtRecords(challenge.ChallengeRecordName, token);
        var initialOutcome = await service.VerifyRegisteredAsync(challenge.Id);
        Assert.Equal(DomainVerificationStatus.Verified, initialOutcome.Challenge.Status);

        var allowedBeforeDrift = RouteBindingRegistry.Resolve(service.GetRoutes(), scope, route.Identity);
        Assert.True(allowedBeforeDrift.IsAllowed);

        // Simulate DNS drift by removing the TXT record.
        dns.ClearTxtRecords(challenge.ChallengeRecordName);
        clock.Advance(TimeSpan.FromMinutes(15));

        var driftOutcome = await service.VerifyRegisteredAsync(challenge.Id);

        Assert.Equal(DomainVerificationStatus.Verified, driftOutcome.PreviousStatus);
        Assert.Equal(DomainVerificationStatus.Failed, driftOutcome.Challenge.Status);
        Assert.True(driftOutcome.DriftDetected);
        Assert.True(driftOutcome.RouteDisabled);
        Assert.NotNull(driftOutcome.UpdatedRoute);
        Assert.False(driftOutcome.UpdatedRoute!.IsEnabled);
        Assert.Equal(RouteVerificationState.Suspended, driftOutcome.UpdatedRoute.Verification);

        var storedRoute = service.GetRoute(route.Id);
        Assert.NotNull(storedRoute);
        Assert.False(storedRoute!.IsEnabled);

        var decisionAfterDrift = RouteBindingRegistry.Resolve(service.GetRoutes(), scope, route.Identity);
        Assert.False(decisionAfterDrift.IsAllowed);
        Assert.Contains(RouteBindingDenial.Disabled, decisionAfterDrift.Denials);
    }

    [Fact]
    public void BindRoute_Rejects_Cross_Scope_Route()
    {
        var clock = new TestClock(BaseTime);
        var dns = new FakeDnsTxtResolver();
        var service = new DomainVerificationService(dns, clock);

        var challenge = service.IssueChallenge(
            Guid.Parse("99999999-9999-9999-9999-999999999999"),
            MakeScope("tenant_alpha"),
            "mail.alpha.invalid",
            "mailer-verify-scope-0001");

        var foreignRoute = MakeVerifiedRoute(MakeScope("tenant_beta"), "route-beta-r1");

        Assert.Throws<InvalidOperationException>(() => service.BindRoute(challenge.Id, foreignRoute));
    }

    private sealed class FakeDnsTxtResolver : IDnsTxtResolver
    {
        private readonly Dictionary<string, IReadOnlyList<string>> _records = new(StringComparer.OrdinalIgnoreCase);

        public void SetTxtRecords(string recordName, params string[] values) =>
            _records[recordName] = Array.AsReadOnly(values);

        public void ClearTxtRecords(string recordName) => _records.Remove(recordName);

        public Task<IReadOnlyList<string>> ResolveTxtRecordsAsync(
            string recordName,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_records.TryGetValue(recordName, out var values)
                ? values
                : (IReadOnlyList<string>)Array.Empty<string>());
        }
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now;

        public TestClock(DateTimeOffset initial) => _now = initial;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
