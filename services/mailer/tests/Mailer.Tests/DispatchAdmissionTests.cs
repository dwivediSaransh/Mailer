using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Routing;
using Mailer.Domain.Suppression;
using Mailer.Domain.Tenancy;
using Mailer.Application.Routing;
using Mailer.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Xunit;

using App = Mailer.Application.Dispatch;
using Persist = Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using StoreFixture = Mailer.Tests.DispatchAdmissionStoreTests.StoreFixture;

namespace Mailer.Tests;

/// <summary>
/// Focused coverage for MLR-0095 atomic admission. The decision matrix runs against a deterministic
/// fake of the admission snapshot port so every branch (current/stale/expired/terminal lease, pinned
/// and disabled route, pause and circuit, suppression and scope) is asserted without a database; the
/// separate DispatchAdmissionStoreTests class runs the same rules against the real Postgres schema and
/// the transactional store. No live mail and no transport are used.
/// </summary>
public sealed class DispatchAdmissionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LeaseEnd = Now.AddSeconds(30);

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create("tenant-1"),
        AppId.Create("app-1"),
        StreamId.Create("stream-1"));

    private static readonly Scope OtherScope = Scope.Create(
        TenantId.Create("tenant-2"),
        AppId.Create("app-2"),
        StreamId.Create("stream-2"));

    private static readonly RouteVersion Route = CreateRoute("route-1", Scope);
    private static readonly RouteVersion OtherRoute = CreateRoute("route-2", OtherScope);
    private static readonly RouteVersion DisabledRoute = CreateRoute("route-3", Scope, enabled: false);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeAdmissionStore : App.IDispatchAdmissionStore
    {
        public App.AdmissionSnapshot? Snapshot { get; set; }

        public Func<App.AdmissionRequest, DateTimeOffset, CancellationToken, Task<App.AdmissionSnapshot>>? Reader { get; set; }

        public int Reads { get; private set; }

        public Task<App.AdmissionSnapshot> ReadSnapshotAsync(
            App.AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            Reads++;
            return Reader is null
                ? Task.FromResult(Snapshot ?? throw new InvalidOperationException("The fake store has no snapshot."))
                : Reader(request, now, cancellationToken);
        }
    }

    private static App.AdmissionSnapshot Snapshot(
        string owner = "worker-1",
        long fence = 1,
        DateTimeOffset? leaseExpiresAt = null,
        bool terminal = false,
        IEnumerable<SuppressionRecord>? suppressions = null) =>
        new(
            LeaseExists: true,
            LeaseOwner: owner,
            Fence: fence,
            LeaseExpiresAt: leaseExpiresAt ?? LeaseEnd,
            IsTerminal: terminal,
            SuppressionMatches: suppressions is null ? Array.Empty<SuppressionRecord>() : suppressions.ToList());

    private static App.AdmissionRequest Request(
        RouteVersion? route = null,
        Scope? scope = null,
        string recipient = "user@example.invalid",
        string owner = "worker-1",
        long fence = 1,
        Guid? attempt = null) =>
        new(
            AttemptId: attempt ?? Guid.NewGuid(),
            LeaseOwner: owner,
            Fence: fence,
            Route: route ?? Route,
            Scope: scope ?? Scope,
            Recipient: recipient);

    private static RouteVersion CreateRoute(string id, Scope scope, bool enabled = true) =>
        RouteVersion.Create(
            RouteVersionId.Create(id),
            scope,
            SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dns"),
            "smtp",
            "instance-1",
            "secret-ref",
            "options-ref",
            RouteLimits.Create(10, 1024 * 1024),
            RouteVerificationState.Verified,
            enabled);

    private static (App.AdmissionDecision Decision, FakeAdmissionStore Store) Evaluate(
        App.AdmissionRequest request,
        App.AdmissionSnapshot? snapshot = null,
        RoutePauseService? pauses = null,
        RouteHealthService? health = null)
    {
        var store = new FakeAdmissionStore { Snapshot = snapshot ?? Snapshot() };
        var decision = App.DispatchAdmission.EvaluateAsync(
            request,
            store,
            pauses ?? new RoutePauseService(new FixedTimeProvider(Now)),
            health ?? new RouteHealthService(new FixedTimeProvider(Now)),
            new FixedTimeProvider(Now)).GetAwaiter().GetResult();
        return (decision, store);
    }

    [Fact]
    public async Task Admitted_When_Lease_Is_Current_Route_Healthy_And_Recipient_Is_Not_Suppressed()
    {
        var (decision, store) = Evaluate(Request());

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsDenied);
        Assert.Equal(App.AdmissionDenial.None, decision.Denial);
        Assert.Equal(Route, decision.Route);
        Assert.Equal(1, decision.Fence);
        Assert.Equal("worker-1", decision.LeaseOwner);
        Assert.Equal(LeaseEnd, decision.LeaseExpiresAt);
        Assert.Contains("admitted", decision.AuditReason, StringComparison.Ordinal);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Stale_Fence_Is_Denied_And_Current_Fence_Is_Admitted()
    {
        var stale = Evaluate(Request(fence: 1), Snapshot(fence: 999));
        Assert.False(stale.Decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseStale, stale.Decision.Denial);
        Assert.Null(stale.Decision.Route);
        Assert.Null(stale.Decision.LeaseExpiresAt);
        Assert.Contains(App.DispatchAdmission.AuditLeaseStale, stale.Decision.AuditReason, StringComparison.Ordinal);

        var current = Evaluate(Request(fence: 1), Snapshot(fence: 1));
        Assert.True(current.Decision.IsAllowed);
        Assert.Equal(1, current.Decision.Fence);
    }

    [Fact]
    public async Task Stale_Owner_Is_Denied_Even_With_A_Valid_Fence()
    {
        var (decision, store) = Evaluate(Request(owner: "worker-1", fence: 1), Snapshot(owner: "worker-2", fence: 1));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseStale, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Expired_Lease_Is_Denied_Before_Pause_Or_Suppression_Is_Consulted()
    {
        var pauses = new RoutePauseService(new FixedTimeProvider(Now));
        pauses.PauseRoute(Route, "operator", "test pause", Now);
        var suppressed = SuppressionRecord.Create(
            Scope,
            "user@example.invalid",
            SuppressionReason.Complaint,
            "test-ns",
            "evt-1",
            Now);

        var (decision, store) = Evaluate(
            Request(),
            Snapshot(leaseExpiresAt: Now.AddSeconds(-1), suppressions: new[] { suppressed }),
            pauses: pauses);

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseExpired, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Terminal_Lease_Is_Denied()
    {
        var (decision, store) = Evaluate(Request(), Snapshot(terminal: true));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.AttemptTerminal, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Missing_Lease_Is_Denied()
    {
        var store = new FakeAdmissionStore
        {
            Reader = (_, _, _) => Task.FromResult(new App.AdmissionSnapshot(
                LeaseExists: false,
                LeaseOwner: string.Empty,
                Fence: 0,
                LeaseExpiresAt: default,
                IsTerminal: false,
                SuppressionMatches: Array.Empty<SuppressionRecord>()))
        };

        var decision = await App.DispatchAdmission.EvaluateAsync(
            Request(),
            store,
            new RoutePauseService(new FixedTimeProvider(Now)),
            new RouteHealthService(new FixedTimeProvider(Now)),
            new FixedTimeProvider(Now));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseNotFound, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Paused_Route_Is_Denied_And_No_Alternate_Is_Considered()
    {
        var pauses = new RoutePauseService(new FixedTimeProvider(Now));
        pauses.PauseRoute(Route, "operator", "test pause", Now);

        var (decision, store) = Evaluate(Request(), Snapshot(), pauses: pauses);

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RoutePaused, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Contains(App.DispatchAdmission.AuditRouteDenied, decision.AuditReason, StringComparison.Ordinal);
        Assert.Contains("paused", decision.AuditReason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Open_Circuit_Is_Denied()
    {
        var health = new RouteHealthService(new FixedTimeProvider(Now), new RouteHealthOptions(2, TimeSpan.FromMinutes(1)));
        health.RecordOutcome(Route, succeeded: false, Now, "test failure");
        health.RecordOutcome(Route, succeeded: false, Now, "test failure");

        var (decision, store) = Evaluate(Request(), Snapshot(), health: health);

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RouteCircuitOpen, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Suppressed_Recipient_Is_Denied()
    {
        var suppressed = SuppressionRecord.Create(
            Scope,
            "user@example.invalid",
            SuppressionReason.Complaint,
            "test-ns",
            "evt-2",
            Now);

        var (decision, store) = Evaluate(Request(), Snapshot(suppressions: new[] { suppressed }));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.RecipientSuppressed, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
        Assert.Contains(App.DispatchAdmission.AuditRecipientSuppressed, decision.AuditReason, StringComparison.Ordinal);
        Assert.Equal(1, store.Reads);
    }

    [Fact]
    public async Task Suppression_For_Another_Recipient_Does_Not_Block()
    {
        var other = SuppressionRecord.Create(
            Scope,
            "other@example.invalid",
            SuppressionReason.Complaint,
            "test-ns",
            "evt-3",
            Now);

        var (decision, _) = Evaluate(Request(), Snapshot(suppressions: new[] { other }));

        Assert.True(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.None, decision.Denial);
    }

    [Fact]
    public async Task Invalid_Input_Is_Rejected_Before_The_Store_Is_Called()
    {
        var cases = new (string Name, App.AdmissionRequest Request)[]
        {
            ("empty_attempt", Request(attempt: Guid.Empty)),
            ("empty_owner", Request(owner: "")),
            ("padded_owner", Request(owner: " worker-1")),
            ("whitespace_owner", Request(owner: "worker 1")),
            ("zero_fence", Request(fence: 0)),
            ("negative_fence", Request(fence: -1)),
            ("null_route", new App.AdmissionRequest(Guid.NewGuid(), "worker-1", 1, null!, Scope, "user@example.invalid")),
            ("default_scope", Request(scope: default(Scope))),
            ("empty_recipient", Request(recipient: "")),
            ("invalid_recipient", Request(recipient: "not-an-address")),
            ("route_scope_mismatch", Request(route: OtherRoute, scope: Scope)),
            ("disabled_route", Request(route: DisabledRoute))
        };

        foreach (var (name, request) in cases)
        {
            var store = new FakeAdmissionStore { Snapshot = Snapshot() };
            var decision = await App.DispatchAdmission.EvaluateAsync(
                request,
                store,
                new RoutePauseService(new FixedTimeProvider(Now)),
                new RouteHealthService(new FixedTimeProvider(Now)),
                new FixedTimeProvider(Now));

            Assert.True(decision.IsDenied, name);
            Assert.Equal(0, store.Reads);
        }
    }

    [Fact]
    public async Task Store_Read_Failure_Is_Fail_Closed()
    {
        var store = new FakeAdmissionStore
        {
            Reader = (_, _, _) => throw new InvalidOperationException("database unavailable")
        };

        var decision = await App.DispatchAdmission.EvaluateAsync(
            Request(),
            store,
            new RoutePauseService(new FixedTimeProvider(Now)),
            new RouteHealthService(new FixedTimeProvider(Now)),
            new FixedTimeProvider(Now));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.AdmissionUnavailable, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
    }

    [Fact]
    public async Task A_Denied_Decision_Never_Carries_A_Route_Or_Lease_Expiry()
    {
        var pauses = new RoutePauseService(new FixedTimeProvider(Now));
        pauses.PauseRoute(Route, "operator", "test pause", Now);
        var suppressed = SuppressionRecord.Create(
            Scope,
            "user@example.invalid",
            SuppressionReason.Complaint,
            "test-ns",
            "evt-4",
            Now);

        var denied = new (string Name, App.AdmissionDecision Decision)[]
        {
            ("stale_fence", Evaluate(Request(fence: 1), Snapshot(fence: 2)).Decision),
            ("expired_lease", Evaluate(Request(), Snapshot(leaseExpiresAt: Now.AddSeconds(-1))).Decision),
            ("terminal", Evaluate(Request(), Snapshot(terminal: true)).Decision),
            ("paused_route", Evaluate(Request(), Snapshot(), pauses: pauses).Decision),
            ("suppressed", Evaluate(Request(), Snapshot(suppressions: new[] { suppressed })).Decision)
        };

        foreach (var (name, decision) in denied)
        {
            Assert.True(decision.IsDenied, name);
            Assert.NotEqual(App.AdmissionDenial.None, decision.Denial);
            Assert.Null(decision.Route);
            Assert.Null(decision.LeaseExpiresAt);
            Assert.Null(decision.LeaseOwner);
        }
    }
}

/// <summary>
/// Integration coverage for the real transactional store and the versioned 001-008 schema. These cases
/// run against the disposable per-fixture PostgreSQL database and prove the row lock, the fence handoff
/// and the suppression scope predicate that the fake-store decision matrix cannot exercise.
/// </summary>
public sealed class DispatchAdmissionStoreTests : IClassFixture<StoreFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 30, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset LeaseEnd = Now.AddSeconds(30);

    private static readonly Scope Scope = Scope.Create(
        TenantId.Create("tenant-1"),
        AppId.Create("app-1"),
        StreamId.Create("stream-1"));

    private static readonly Scope OtherScope = Scope.Create(
        TenantId.Create("tenant-2"),
        AppId.Create("app-2"),
        StreamId.Create("stream-2"));

    private static readonly RouteVersion Route = RouteVersion.Create(
        RouteVersionId.Create("route-1"),
        Scope,
        SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dns"),
        "smtp",
        "instance-1",
        "secret-ref",
        "options-ref",
        RouteLimits.Create(10, 1024 * 1024),
        RouteVerificationState.Verified,
        true);

    private readonly StoreFixture _fixture;

    public DispatchAdmissionStoreTests(StoreFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StoreAdapter : App.IDispatchAdmissionStore
    {
        private readonly Persist.DispatchAdmissionStore _store;

        public StoreAdapter(Persist.MailerDbContext context) => _store = new Persist.DispatchAdmissionStore(context);

        public async Task<App.AdmissionSnapshot> ReadSnapshotAsync(
            App.AdmissionRequest request,
            DateTimeOffset now,
            CancellationToken cancellationToken = default)
        {
            var snapshot = await _store.ReadSnapshotAsync(
                request.AttemptId,
                request.LeaseOwner,
                request.Fence,
                request.Scope,
                request.Recipient,
                now,
                cancellationToken);

            return new App.AdmissionSnapshot(
                snapshot.LeaseExists,
                snapshot.LeaseOwner,
                snapshot.Fence,
                snapshot.LeaseExpiresAt,
                snapshot.IsTerminal,
                snapshot.SuppressionMatches);
        }
    }

    private async Task<Persist.AttemptLeaseResult> ClaimAsync(Guid attempt, string owner, DateTimeOffset now) =>
        await new Persist.AttemptLeaseStore(_fixture.CreateContext())
                    .ClaimAsync(attempt, owner, TimeSpan.FromSeconds(30), now);

    private async Task<App.AdmissionDecision> EvaluateAsync(
        Persist.MailerDbContext context,
        App.AdmissionRequest request,
        RoutePauseService? pauses = null,
        DateTimeOffset? now = null)
    {
        var evaluationAt = now ?? Now;
        var decision = await App.DispatchAdmission.EvaluateAsync(
            request,
            new StoreAdapter(context),
            pauses ?? new RoutePauseService(new FixedTimeProvider(evaluationAt)),
            new RouteHealthService(new FixedTimeProvider(evaluationAt)),
            new FixedTimeProvider(evaluationAt));

        return decision;
    }

    [Fact]
    public async Task ReadSnapshot_Pins_The_Current_Lease_And_Applicable_Suppression_Rows()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        await using var context = _fixture.CreateContext();
        var suppressionStore = new Persist.SuppressionStore(context);
        var suppression = SuppressionRecord.Create(
            Scope,
            "user@example.invalid",
            SuppressionReason.Complaint,
            "test-ns",
            "evt-1",
            Now);
        var write = await suppressionStore.RecordAsync(suppression, CancellationToken.None);
        Assert.Equal(Persist.SuppressionWriteStatus.Recorded, write.Status);

        var snapshot = await new Persist.DispatchAdmissionStore(context).ReadSnapshotAsync(
            attempt,
            "worker-1",
            claimed.Lease!.Fence,
            Scope,
            "user@example.invalid",
            Now,
            CancellationToken.None);

        Assert.True(snapshot.LeaseExists);
        Assert.Equal("worker-1", snapshot.LeaseOwner);
        Assert.Equal(claimed.Lease!.Fence, snapshot.Fence);
        Assert.Equal(LeaseEnd, snapshot.LeaseExpiresAt);
        Assert.False(snapshot.IsTerminal);
        Assert.Single(snapshot.SuppressionMatches);
                Assert.Equal(suppression.Id, snapshot.SuppressionMatches[0].Id);
                Assert.Equal("user@example.invalid", snapshot.SuppressionMatches[0].Recipient);
    }

    [Fact]
    public async Task A_Superseded_Fence_Is_Reported_Stale_By_The_Admission_Service()
    {
        var attempt = Guid.NewGuid();
        var first = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(first.IsClaimed);

        var later = Now.AddSeconds(31);
        var takeover = await ClaimAsync(attempt, "worker-2", later);
        Assert.True(takeover.IsClaimed);
        Assert.Equal(first.Lease!.Fence + 1, takeover.Lease!.Fence);

        await using var context = _fixture.CreateContext();

        var stale = await EvaluateAsync(
            context,
            new App.AdmissionRequest(attempt, "worker-1", first.Lease!.Fence, Route, Scope, "user@example.invalid"));

        Assert.False(stale.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseStale, stale.Denial);
        Assert.Null(stale.Route);

        var current = await EvaluateAsync(
            context,
            new App.AdmissionRequest(attempt, "worker-2", takeover.Lease!.Fence, Route, Scope, "user@example.invalid"),
            now: later);

        Assert.True(current.IsAllowed);
        Assert.Equal(takeover.Lease.Fence, current.Fence);
        Assert.Same(Route, current.Route);
    }

    [Fact]
    public async Task An_Expired_Lease_Is_Denied_Before_Suppression_Is_Consulted()
    {
        var attempt = Guid.NewGuid();
        var claimed = await ClaimAsync(attempt, "worker-1", Now);
        Assert.True(claimed.IsClaimed);

        var pauses = new RoutePauseService(new FixedTimeProvider(Now));
        pauses.PauseRoute(Route, "operator", "test pause", Now);

        await using var context = _fixture.CreateContext();
        var store = new Persist.SuppressionStore(context);
        await store.RecordAsync(
            SuppressionRecord.Create(
                Scope,
                "user@example.invalid",
                SuppressionReason.Complaint,
                "test-ns",
                "evt-2",
                Now),
            CancellationToken.None);

        var expired = Now.AddSeconds(31);
        var decision = await App.DispatchAdmission.EvaluateAsync(
            new App.AdmissionRequest(attempt, "worker-1", claimed.Lease!.Fence, Route, Scope, "user@example.invalid"),
            new StoreAdapter(context),
            pauses,
            new RouteHealthService(new FixedTimeProvider(expired)),
            new FixedTimeProvider(expired));

        Assert.False(decision.IsAllowed);
        Assert.Equal(App.AdmissionDenial.LeaseExpired, decision.Denial);
        Assert.Null(decision.Route);
        Assert.Null(decision.LeaseExpiresAt);
    }

    [Fact]
        public async Task Suppression_Read_Is_Scoped_To_The_Recipient_And_Scope()
        {
            var attempt = Guid.NewGuid();
            var claimed = await ClaimAsync(attempt, "worker-1", Now);
            Assert.True(claimed.IsClaimed);

            await using var context = _fixture.CreateContext();
            var store = new Persist.SuppressionStore(context);
            await store.RecordAsync(
                SuppressionRecord.CreateGlobal("user@example.invalid", SuppressionReason.Complaint, Now),
                CancellationToken.None);
            await store.RecordAsync(
                SuppressionRecord.Create(
                    OtherScope,
                    "user@example.invalid",
                    SuppressionReason.Complaint,
                    "test-ns",
                    "evt-3",
                    Now),
                CancellationToken.None);

            var snapshot = await new Persist.DispatchAdmissionStore(context).ReadSnapshotAsync(
                attempt,
                "worker-1",
                claimed.Lease!.Fence,
                Scope,
                "user@example.invalid",
                Now,
                CancellationToken.None);

            Assert.True(snapshot.LeaseExists);
            Assert.Single(snapshot.SuppressionMatches);
            Assert.Equal(SuppressionScopeKind.Global, snapshot.SuppressionMatches[0].ScopeKind);
        }

    public sealed class StoreFixture : IAsyncLifetime
    {
        private const string CreateFileName = "005_attempt_lease.sql";

        public PostgresFixture Fixture = null!;

        public string ConnectionString = "";

        private string _database = "";

        public async Task InitializeAsync()
        {
            Fixture = await PostgresFixture.StartAsync();
            _database = $"mailer_admission_{Guid.NewGuid():N}";
            ConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(Fixture.ConnectionString)
            {
                Database = _database
            }.ConnectionString;

            await ExecuteAdminAsync($"CREATE DATABASE \"{_database}\";");
            await ApplyMigration("001_tenancy.sql");
            await ApplyMigration("002_credentials.sql");
            await ApplyMigration("003_intake.sql");
            await ApplyMigration("004_quota.sql");
            await ApplyMigration(CreateFileName);
            await ApplyMigration("006_templates.sql");
            await ApplyMigration("007_events.sql");
            await ApplyMigration("008_suppression.sql");
        }

        public async Task DisposeAsync()
        {
            try
            {
                await ExecuteAdminAsync($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)");
            }
            catch (Npgsql.PostgresException)
            {
                // The disposable database may already be gone; cleanup must not mask a result.
            }

            await Fixture.DisposeAsync();
        }

        public MailerDbContext CreateContext() =>
            new(new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<MailerDbContext>()
                .UseNpgsql(ConnectionString)
                .Options);

        public async Task ResetAsync() => await ExecuteAsync("TRUNCATE mailer_attempt_leases, mailer_suppressions;");

        public async Task ApplyMigration(string fileName)
        {
            await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(ReadMigration(fileName), connection);
            await command.ExecuteNonQueryAsync();
        }

        public string ReadMigration(string fileName) =>
            File.ReadAllText(Path.Combine(FindMigrationsDirectory(), fileName));

        private static string FindMigrationsDirectory()
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(
                    directory.FullName,
                    "services/mailer/src/Mailer.Persistence.PostgreSql/Migrations");
                if (File.Exists(Path.Combine(candidate, CreateFileName)))
                {
                    return candidate;
                }
            }

            throw new InvalidOperationException(
                $"Could not locate the Mailer migrations above the test output; run the tests from the Mailer checkout.");
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task ExecuteAdminAsync(string sql) => await ExecuteAdminOnAsync(ConnectionString, sql);

        public static async Task ExecuteAdminOnAsync(string connectionString, string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(
                new Npgsql.NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres" }.ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}