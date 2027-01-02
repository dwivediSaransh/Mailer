using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Domain.Routing;
using Mailer.Domain.Tenancy;
using Mailer.Ports;
using Mailer.Transport.Fake;
using Mailer.Transport.Ses;
using Mailer.Worker.Hosting;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// MLR-0080: adapter factories are wired only behind the local/approved nonlocal guard.
/// Local defaults to the fixture or the explicitly injected SES mock seam; real client
/// construction requires an approved, enabled, verified SES v2 route with a matching instance,
/// a region, a scoped workload identity and scoped sender/configuration-set references.
/// The factory is mocked here, so no real SES client or dispatch is constructed.
/// </summary>
public sealed class TransportRegistrationTests
{
    private const string TenantText = "tenant_fixture";
    private const string AppText = "app_fixture";
    private const string StreamText = "stream_transactional";
    private const string InstanceId = "ses-instance-1";

    private static IReadOnlyDictionary<string, string?> LocalSettings(
        string? instanceId = null,
        string? mock = null,
        string? region = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Mailer:Transport:RuntimeMode"] = "Local",
            ["Mailer:Transport:SenderAddress"] = "news@example.com",
            ["Mailer:Transport:Recipients"] = "alice@example.invalid"
        };

        if (instanceId is not null)
        {
            values["Mailer:Transport:InstanceId"] = instanceId;
        }

        if (mock is not null)
        {
            values["Mailer:Ses:Mock"] = mock;
        }

        if (region is not null)
        {
            values["Mailer:Ses:Region"] = region;
        }

        return values;
    }

    private static IReadOnlyDictionary<string, string?> RemoteSettings(
        bool approved = true,
        string? instanceId = InstanceId,
        string? region = "us-east-1",
        string? from = "news@example.com",
        string? configurationSet = "vision-config-set",
        string? workloadIdentity = "vision-workload",
        string? tenantName = "vision-provider-tenant")
    {
        var values = new Dictionary<string, string?>
        {
            ["Mailer:Transport:RuntimeMode"] = "Remote"
        };

        if (approved)
        {
            values["Mailer:Transport:NonlocalApproved"] = "true";
        }

        if (instanceId is not null)
        {
            values["Mailer:Transport:InstanceId"] = instanceId;
        }

        if (region is not null)
        {
            values["Mailer:Ses:Region"] = region;
        }

        if (from is not null)
        {
            values["Mailer:Ses:RouteOptions:options-ref:FromEmailAddress"] = from;
        }

        if (configurationSet is not null)
        {
            values["Mailer:Ses:RouteOptions:options-ref:ConfigurationSetName"] = configurationSet;
        }

        if (tenantName is not null)
        {
            values["Mailer:Ses:RouteOptions:options-ref:TenantName"] = tenantName;
        }

        if (workloadIdentity is not null)
        {
            values["Mailer:Ses:WorkloadIdentity"] = workloadIdentity;
        }

        return values;
    }

    private static Scope TenantScope() => Scope.Create(
        TenantId.Create(TenantText),
        AppId.Create(AppText),
        StreamId.Create(StreamText));

    private static RouteVersion Route(
        string instanceId = InstanceId,
        string transportKey = "ses-v2",
        RouteVerificationState verification = RouteVerificationState.Verified,
        bool enabled = true) =>
        RouteVersion.Create(
            RouteVersionId.Create("vision-tx-r1"),
            TenantScope(),
            SenderIdentity.Create(TenantScope(), SenderVerificationStatus.Verified, "dkim"),
            transportKey,
            instanceId,
            "credential-ref",
            "options-ref",
            RouteLimits.Create(50, 1024 * 1024),
            verification,
            enabled);

    /// <summary>
    /// The composition-root factory, mocked: it maps the guarded request to the fixture or the
    /// SES mock seam and never builds a real provider client. A remote request must never reach
    /// this factory unless the guard passed.
    /// </summary>
    private static IEmailTransport Build(AdapterFactoryRequest request) => request.Kind switch
    {
        TransportAdapterKind.Fake => new FakeEmailTransport(request.TransportInstanceId),
        TransportAdapterKind.InjectedMock => new SesEmailTransport(
            new MockSesSubmitClient(request.TransportInstanceId),
            request.TransportInstanceId),
        _ => throw new InvalidOperationException(
            "The mocked composition-root factory must not build a remote client in this test.")
    };

    private static TransportSubmission ValidSubmission() => new()
    {
        TenantId = TenantText,
        MessageId = "msg_fixture_0001",
        AttemptId = "atm_fixture_0001",
        RouteVersionId = "vision-tx-r1",
        SenderIdentityId = "identity_fixture_0001",
        Recipient = new TransportRecipient
        {
            RecipientId = "rcp_fixture_0001",
            Address = "alice@example.invalid"
        },
        ContentRef = "content_fixture_0001",
        ContentHash = new string('a', 64),
        RenderedMime = Encoding.UTF8.GetBytes("Subject: fixture\r\n\r\nbody"),
        ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        Metadata = new Dictionary<string, string> { ["template_id"] = "fixture" }
    };

    [Fact]
    public void Default_local_settings_resolve_to_fake_without_real_construction()
    {
        AdapterFactoryRequest plan = TransportRegistration.Resolve(LocalSettings(), null);

        Assert.Equal(TransportAdapterKind.Fake, plan.Kind);
        Assert.Equal(TransportRegistration.DefaultFakeInstanceId, plan.TransportInstanceId);
        Assert.Null(plan.Region);
        Assert.Null(plan.FromEmailAddress);
        Assert.Null(plan.ConfigurationSetName);
        Assert.Null(plan.WorkloadIdentity);

        IEmailTransport transport = TransportRegistration.Create(LocalSettings(), null, Build);

        Assert.IsType<FakeEmailTransport>(transport);
    }

    [Fact]
    public async Task Explicit_local_ses_mock_injection_uses_the_mock_seam()
    {
        IReadOnlyDictionary<string, string?> settings = LocalSettings(mock: "true");

        AdapterFactoryRequest plan = TransportRegistration.Resolve(settings, null);
        Assert.Equal(TransportAdapterKind.InjectedMock, plan.Kind);

        IEmailTransport transport = TransportRegistration.Create(settings, null, Build);
        SubmissionResult result = await transport.SubmitAsync(ValidSubmission(), CancellationToken.None);

        Assert.Equal(SubmissionOutcome.AcceptedByTransport, result.Outcome);
        Assert.StartsWith("ses-fixture-receipt-", result.TransportReceiptId, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_runtime_with_an_ses_region_refuses_before_any_construction()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(LocalSettings(region: "us-east-1"), null, factory));

        Assert.Contains("SES region", exception.Message);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_without_a_pinned_route_refuses()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(), null, factory));

        Assert.Contains("no pinned route version", exception.Message);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_without_explicit_approval_refuses()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(approved: false), Route(), factory));

        Assert.Contains("NonlocalApproved", exception.Message);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_refuses_unverified_or_disabled_routes()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(), Route(verification: RouteVerificationState.Unverified), factory));
        Assert.False(factoryCalled);

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(), Route(enabled: false), factory));
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_refuses_a_non_ses_route()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(), Route(transportKey: "postal-api"), factory));

        Assert.Contains("postal-api", exception.Message);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_refuses_an_instance_that_does_not_match_the_verified_route()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(instanceId: "other-instance"), Route(), factory));

        Assert.Contains("does not match", exception.Message);
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Nonlocal_construction_refuses_missing_scoped_workload_identity_or_region()
    {
        bool factoryCalled = false;
        TransportAdapterFactory factory = _ =>
        {
            factoryCalled = true;
            return new FakeEmailTransport();
        };

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(workloadIdentity: null), Route(), factory));
        Assert.False(factoryCalled);

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(region: null), Route(), factory));
        Assert.False(factoryCalled);

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(from: null), Route(), factory));
        Assert.False(factoryCalled);

        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(configurationSet: null), Route(), factory));
        Assert.False(factoryCalled);
    }

    [Fact]
    public void Unpinned_or_malformed_provider_tenant_refuses_before_factory()
    {
        var settings = new Dictionary<string, string?>(RemoteSettings(tenantName: null))
        {
            ["Mailer:Ses:RouteOptions:other-options:TenantName"] = "other-tenant"
        };
        Assert.Throws<InvalidOperationException>(() => TransportRegistration.Create(settings, Route(), Build));
        Assert.Throws<InvalidOperationException>(() =>
            TransportRegistration.Create(RemoteSettings(tenantName: "bad tenant"), Route(), Build));
    }

    [Fact]
    public void Sender_and_configuration_set_cannot_come_from_another_options_reference()
    {
        var settings = new Dictionary<string, string?>(RemoteSettings(from: null, configurationSet: null))
        {
            ["Mailer:Ses:RouteOptions:other-options:FromEmailAddress"] = "from@other.invalid",
            ["Mailer:Ses:RouteOptions:other-options:ConfigurationSetName"] = "other-set",
            ["Mailer:Ses:FromEmailAddress"] = "from@legacy.invalid",
            ["Mailer:Ses:ConfigurationSetName"] = "legacy-set"
        };
        Assert.Throws<InvalidOperationException>(() => TransportRegistration.Resolve(settings, Route()));
    }

    [Fact]
    public void Approved_nonlocal_route_reaches_the_factory_with_exact_scoped_request()
    {
        AdapterFactoryRequest? seen = null;
        TransportAdapterFactory factory = request =>
        {
            seen = request;
            return new FakeEmailTransport(request.TransportInstanceId);
        };

        IEmailTransport transport = TransportRegistration.Create(RemoteSettings(), Route(), factory);

        Assert.NotNull(seen);
        Assert.Equal(TransportAdapterKind.RemoteApproved, seen!.Kind);
        Assert.Equal(InstanceId, seen.TransportInstanceId);
        Assert.Equal("us-east-1", seen.Region);
        Assert.Equal("news@example.com", seen.FromEmailAddress);
        Assert.Equal("vision-config-set", seen.ConfigurationSetName);
        Assert.Equal("vision-workload", seen.WorkloadIdentity);
        Assert.Equal("vision-provider-tenant", seen.ProviderTenantName);
        Assert.Equal(Route().Id, Assert.IsType<RouteVersion>(seen.VerifiedRoute).Id);
        Assert.IsType<FakeEmailTransport>(transport);
    }
}