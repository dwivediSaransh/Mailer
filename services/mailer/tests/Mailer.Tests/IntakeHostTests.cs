using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused host coverage for the composition root in Mailer.Api/Program.cs. The real API host
/// (routes, API-key authentication, authorization and the intake service) accepts a synthetic
/// POST, commits it through the authorized durable PostgreSQL store, returns a stable scoped id,
/// and serves the same id back through GET; a foreign credential gets one indistinguishable 404,
/// a missing key gets 401 with no commit, and a host without the durable ports refuses to start.
/// Existing isolated PostgreSQL fixture. No live mail, SES, DNS or delivery.
/// </summary>
[Collection("IntakeMigration")]
public sealed class IntakeHostTests : IAsyncLifetime
{
    private static readonly string RawApiKey = "mailer-test-" + new string('a', 21);
    private static readonly string ForeignApiKey = "mailer-foreign-test-" + new string('b', 21);
    private const string SeededSenderId = "11111111-1111-1111-1111-111111111111";
    private const string ForeignSenderId = "99999999-9999-9999-9999-999999999999";
    private const string UnverifiedSenderId = "44444444-4444-4444-4444-444444444444";
    private const string SubstituteSenderId = "55555555-5555-5555-5555-555555555555";
    private const string SingleRecipientJson = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""";

    private static readonly Guid CredentialId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignCredentialId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");
    private static readonly Scope Scope = Scope.Create(Tenant, App, StreamId.Create("transactional"));
    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("globex"),
        App,
        StreamId.Create("transactional"));
    private static readonly TemplateVariableSchema NameSchema = TemplateVariableSchema.Create(
        [TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096)]);

    private readonly IntakeMigrationFixture _fixture;

    private WebApplicationFactory<Program> _factory = null!;

    private HttpClient _client = null!;

    public IntakeHostTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        // The shared intake fixture applies 001-003 only. This endpoint commits quota reservations
        // and counters through 004_quota.sql, so ensure that schema exists before any request; the
        // guard makes the per-test initialization idempotent.
        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'mailer_quota_reservations'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("004_quota.sql"));
        }

        if (await _fixture.ScalarAsync<long>("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'mailer_templates' AND column_name = 'variable_schema'
            """) == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("006_templates.sql") + "\n" +
                _fixture.ReadMigration("021_template_variable_schema.sql"));
        }

        if (!await _fixture.ScalarAsync<bool>("SELECT to_regclass('mailer_message_sender_bindings') IS NOT NULL"))
        {
            foreach (string migration in new[]
            {
                "010_retention_audit.sql", "022_route_versions.sql", "023_rendered_payload_message_scope.sql",
                "024_message_sender_bindings.sql"
            })
            {
                await _fixture.ExecuteAsync(_fixture.ReadMigration(migration));
            }
        }

        // The fixture resets intake rows only; quota counters and reservations are per-test state
        // because a 429 path consumes a scoped budget, so reset them here.
        await _fixture.ExecuteAsync("TRUNCATE mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();
        await _fixture.ExecuteAsync(
            $"""
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES
                ('{ForeignSenderId}', 'globex', 'billing', 'transactional', 1, 'dkim', now()),
                ('{UnverifiedSenderId}', 'acme', 'billing', 'transactional', 0, 'manual', now());
            """);
        await using var context = _fixture.CreateContext();
        var templates = new TemplateStore(context);
        await SeedPublishedTemplateAsync(templates, Scope, "welcome", "Hello {{name}}", NameSchema);
        await SeedPublishedTemplateAsync(templates, ForeignScope, "foreign-welcome", "Hello {{name}}", NameSchema);

        _factory = CreateFactory();
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Host_Post_Synthetic_Message_Then_Get_Stable_Scoped_Id()
    {
        using var response = await PostJson(
            _client,
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"},{"address":"bob@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
            "key-intake-host-202");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        MessageAcceptedDto accepted = await ReadBodyAsync<MessageAcceptedDto>(response);
        Guid messageId = Guid.Parse(accepted.MessageId);
        Assert.NotEqual(Guid.Empty, messageId);
        Assert.Equal("queued", accepted.Status);
        Assert.Equal(2, accepted.RecipientIds.Count);

        // The 202 is only returned after the durable commit: one message, two recipients, two
        // pending dispatches, one idempotency record and one two-unit reservation must exist.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state <> 0"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_message_sender_bindings WHERE tenant_id = 'acme' AND app_id = 'billing' AND stream_id = 'transactional'"));
        Assert.Equal(Guid.Parse(SeededSenderId), await ReadSenderBindingAsync(messageId));
        Assert.Equal(0, await CountAsync("mailer_rendered_payloads"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        // The GET returns the same stable id and the persisted recipient ids through the real
        // scoped endpoint, and the body carries no recipient address or provider identifiers.
        using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{messageId:D}");
        getRequest.Headers.Add("X-Api-Key", RawApiKey);
        using var getResponse = await _client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal("application/json", getResponse.Content.Headers.ContentType?.MediaType);

        string json = await getResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("invalid.test", json, StringComparison.OrdinalIgnoreCase);

        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Assert.Equal(messageId.ToString("D"), root.GetProperty("messageId").GetString());
        string[] recipientIds = root
            .GetProperty("recipients")
            .EnumerateArray()
            .Select(recipient => recipient.GetProperty("recipientId").GetString()!)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(accepted.RecipientIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(), recipientIds);
        AssertNoProviderIdentifiers(root, "body");
    }

    [Fact]
    public async Task Host_Foreign_Credential_Cannot_Read_Another_Scopes_Message()
    {
        using var foreign = await PostJson(
            _client,
            Content(ForeignIntakeJson()),
            "key-intake-host-foreign",
            ForeignApiKey);
        Assert.Equal(HttpStatusCode.Accepted, foreign.StatusCode);

        MessageAcceptedDto accepted = await ReadBodyAsync<MessageAcceptedDto>(foreign);

        using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{Guid.Parse(accepted.MessageId):D}");
        getRequest.Headers.Add("X-Api-Key", RawApiKey);
        using var getResponse = await _client.SendAsync(getRequest);

        Assert.Equal(HttpStatusCode.NotFound, getResponse.StatusCode);
        Assert.Equal("application/problem+json", getResponse.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(getResponse);
        Assert.Equal("urn:mailer:problem:not-found", problem.Type);
        Assert.Equal(404, problem.Status);
        Assert.DoesNotContain("accepted_by_transport", await getResponse.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Host_Without_A_Credential_Returns_401_And_Commits_Nothing()
    {
        using var response = await _client.PostAsync(
            "/v1/messages",
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
    }

    [Theory]
    [InlineData(ForeignSenderId)]
    [InlineData(UnverifiedSenderId)]
    [InlineData("55555555-5555-5555-5555-555555555555")]
    [InlineData("not-a-sender-id")]
    public async Task Host_Unresolved_Database_Senders_Are_Denied_Without_Fallback_Or_Writes(string senderId)
    {
        using var factory = CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ISenderIdentityLookup, ThrowingSenderLookup>()));
        using var client = factory.CreateClient();
        using var response = await PostJson(client,
            Content(SingleRecipientJson.Replace(SeededSenderId, senderId, StringComparison.Ordinal)),
            "host-db-sender-denied");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:unauthenticated", problem.Type);
        Assert.Equal("sender identity is unknown.", problem.Detail);
        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_message_sender_bindings"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(0, await CountAsync("mailer_quota_counters"));
    }

    [Fact]
    public async Task Host_Same_Key_With_Different_Content_Returns_409_And_Commits_Nothing()
    {
        string first = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""";
        string conflict = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Grace"}}""";

        using var accepted = await PostJson(_client, Content(first), "key-intake-host-409");
        using var rejected = await PostJson(_client, Content(conflict), "key-intake-host-409");

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(rejected);
        Assert.Equal("urn:mailer:problem:idempotency-conflict", problem.Type);
        Assert.Equal(409, problem.Status);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task Host_Replay_Uses_No_More_Quota_And_Rejected_Intake_Leaves_No_Rows()
    {
        using var accepted = await PostJson(_client, Content(SingleRecipientJson), "host-quota-first");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        using var replay = await PostJson(_client, Content(SingleRecipientJson), "host-quota-first");
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal((await ReadBodyAsync<MessageAcceptedDto>(accepted)).MessageId,
            (await ReadBodyAsync<MessageAcceptedDto>(replay)).MessageId);

        using var next = await PostJson(_client, Content(SingleRecipientJson), "host-quota-second");
        Assert.Equal(HttpStatusCode.Accepted, next.StatusCode);
        using var rejected = await PostJson(_client, Content(SingleRecipientJson), "host-quota-rejected");
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);

        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(2, await CountAsync("mailer_idempotency"));
        Assert.Equal(2, await CountAsync("mailer_message_sender_bindings"));
        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(1, await CountAsync("mailer_quota_counters"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task ProtectedSnapshotKeepsTheExactFrozenRenderAcrossReplayAndQuotaRefusal()
    {
        var provider = new EphemeralDataProtectionProvider();
        using var factory = CreateFactory(quotaLimit: "1", protectSnapshots: true, snapshotProvider: provider);
        using var client = factory.CreateClient();
        using var initial = await PostJson(client, Content(SingleRecipientJson), "protected-first");
        Assert.Equal(HttpStatusCode.Accepted, initial.StatusCode);
        Guid messageId = Guid.Parse((await ReadBodyAsync<MessageAcceptedDto>(initial)).MessageId);

        await using var context = _fixture.CreateContext();
        var payloads = new RetentionStore(context);
        var payload = Assert.IsType<EncryptedRenderedPayload>(await payloads.ReadEncryptedPayloadAsync(messageId, Scope));
        Assert.Equal("mailer/render-snapshot/v1", payload.KeyId);
        byte[] protectedBytes = payload.Ciphertext.ToArray();
        Assert.DoesNotContain("Hello Ada", Encoding.UTF8.GetString(protectedBytes), StringComparison.Ordinal);
        Assert.Null(await payloads.ReadEncryptedPayloadAsync(messageId, ForeignScope));

        byte[] clear = FixtureProtector(provider, Scope, messageId).Unprotect(protectedBytes);
        try
        {
            using var json = JsonDocument.Parse(clear);
            var snapshot = json.RootElement;
            Assert.Equal(1, snapshot.GetProperty("version").GetInt32());
            Assert.Equal("welcome", snapshot.GetProperty("templateId").GetString());
            Assert.Equal(1, snapshot.GetProperty("templateVersion").GetInt32());
            Assert.Equal("Hello Ada", snapshot.GetProperty("plainText").GetString());
            Assert.Contains("Ada", snapshot.GetProperty("html").GetString());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }

        Assert.Throws<CryptographicException>(() => FixtureProtector(provider, ForeignScope, messageId).Unprotect(protectedBytes));
        Assert.Throws<CryptographicException>(() => FixtureProtector(provider, Scope, Guid.NewGuid()).Unprotect(protectedBytes));

        using var replay = await PostJson(client, Content(SingleRecipientJson), "protected-first");
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(messageId, Guid.Parse((await ReadBodyAsync<MessageAcceptedDto>(replay)).MessageId));
        Assert.Equal(protectedBytes, (await payloads.ReadEncryptedPayloadAsync(messageId, Scope))!.Ciphertext.ToArray());

        using var quota = await PostJson(client, Content(SingleRecipientJson), "protected-quota-rejected");
        Assert.Equal(HttpStatusCode.TooManyRequests, quota.StatusCode);
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_recipients"));
        Assert.Equal(1, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_message_sender_bindings"));
        Assert.Equal(1, await CountAsync("mailer_rendered_payloads"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task ProtectionFailureRollsBackIntakeWithoutPartialRows()
    {
        using var factory = CreateFactory(protectSnapshots: true, snapshotProvider: new RefusingProtectionProvider());
        using var client = factory.CreateClient();
        await AssertSnapshotFailureAsync(client, "protected-crypto-rejected");
    }

    [Fact]
    public async Task SnapshotInsertFailureRollsBackIntakeWithoutPartialRows()
    {
        await _fixture.ExecuteAsync("ALTER TABLE mailer_rendered_payloads ADD CONSTRAINT ck_fixture_refuses_snapshot CHECK (false);");
        try
        {
            using var factory = CreateFactory(protectSnapshots: true, snapshotProvider: new EphemeralDataProtectionProvider());
            using var client = factory.CreateClient();
            await AssertSnapshotFailureAsync(client, "protected-store-rejected");
        }
        finally
        {
            await _fixture.ExecuteAsync("ALTER TABLE mailer_rendered_payloads DROP CONSTRAINT ck_fixture_refuses_snapshot;");
        }
    }

    [Fact]
    public void ProtectedSnapshotsRequireLocalIntakeAndAnExplicitDedicatedProvider()
    {
        using var noLocal = CreateFactory(postgresEnabled: false, protectSnapshots: true,
            snapshotProvider: new EphemeralDataProtectionProvider());
        var missingLocal = Assert.Throws<InvalidOperationException>(() => noLocal.CreateClient());
        Assert.Contains("require local PostgreSQL intake", missingLocal.Message, StringComparison.Ordinal);

        using var defaultOnly = CreateFactory(protectSnapshots: true).WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider())));
        var missingProvider = Assert.Throws<InvalidOperationException>(() => defaultOnly.CreateClient());
        Assert.Contains("require a dedicated mailer-render-snapshots data protector", missingProvider.Message,
            StringComparison.Ordinal);
    }

    private async Task AssertSnapshotFailureAsync(HttpClient client, string key)
    {
        using var response = await PostJson(client, Content(SingleRecipientJson), key);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", (await ReadBodyAsync<ProblemDto>(response)).Type);
        await AssertNoIntakeRowsAsync();
    }

    private static IDataProtector FixtureProtector(IDataProtectionProvider provider, Scope scope, Guid messageId) =>
        provider.CreateProtector("mailer/render-snapshot/v1", scope.Tenant.Value, scope.App.Value, scope.Stream.Value,
            messageId.ToString("N"));

    private sealed class RefusingProtectionProvider : IDataProtectionProvider
    {
        public IDataProtector CreateProtector(string purpose) =>
            throw new CryptographicException("The dedicated fixture protector is unavailable.");
    }

    [Fact]
    public async Task ReplayRejectsAnotherVerifiedUuidWithTheSameVerificationMethod()
    {
        const string key = "bound-sender-replay";
        using var accepted = await PostJson(_client, Content(SingleRecipientJson), key);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var original = await ReadBodyAsync<MessageAcceptedDto>(accepted);
        await _fixture.ExecuteAsync($"""
            UPDATE mailer_sender_identities SET verification_method = 'verified-original' WHERE id = '{SeededSenderId}';
            INSERT INTO mailer_sender_identities
                (id, tenant_id, app_id, stream_id, verification_status, verification_method, created_at)
            VALUES ('{SubstituteSenderId}', 'acme', 'billing', 'transactional', 1, 'dkim', now());
            """);

        using var replay = await PostJson(_client,
            Content(SingleRecipientJson.Replace(SeededSenderId, SubstituteSenderId, StringComparison.Ordinal)), key);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal("urn:mailer:problem:idempotency-conflict", (await ReadBodyAsync<ProblemDto>(replay)).Type);
        Assert.Equal(Guid.Parse(SeededSenderId), await ReadSenderBindingAsync(Guid.Parse(original.MessageId)));
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task ConcurrentReplaysUseOneMessageAndOneSenderBinding()
    {
        const string key = "bound-concurrent-replay";
        var responses = await Task.WhenAll(
            PostJson(_client, Content(SingleRecipientJson), key),
            PostJson(_client, Content(SingleRecipientJson), key));
        using var first = responses[0];
        using var second = responses[1];
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var firstId = Guid.Parse((await ReadBodyAsync<MessageAcceptedDto>(first)).MessageId);
        Assert.Equal(firstId, Guid.Parse((await ReadBodyAsync<MessageAcceptedDto>(second)).MessageId));
        Assert.Equal(Guid.Parse(SeededSenderId), await ReadSenderBindingAsync(firstId));
        Assert.Equal(1, await CountAsync("mailer_message_sender_bindings"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task LegacyReplayKeepsTheOriginalMessageWithoutCreatingABinding()
    {
        const string key = "legacy-sender-replay";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var message = Message.Create(Scope, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim"), "welcome", 1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Ada" },
            [Recipient.Create("ada@invalid.test", 0, now)], now.AddHours(1), now);
        await using var context = _fixture.CreateContext();
        var legacy = await new IntakeStore(context).SubmitAsync(message, key, now.AddHours(2), now);
        Assert.True(legacy.IsNew);

        using var replay = await PostJson(_client, Content(SingleRecipientJson), key);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        Assert.Equal(message.Id, Guid.Parse((await ReadBodyAsync<MessageAcceptedDto>(replay)).MessageId));
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_message_sender_bindings"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task RevocationAfterAuthorizationRollsBackTheEntireIntake()
    {
        using var factory = CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Last(descriptor => descriptor.ServiceType == typeof(IScopedSenderIdentityReader));
            services.AddScoped<IScopedSenderIdentityReader>(provider => new RevokingSenderReader(
                (IScopedSenderIdentityReader)original.ImplementationFactory!(provider),
                () => _fixture.ExecuteAsync($"UPDATE mailer_sender_identities SET verification_status = 0 WHERE id = '{SeededSenderId}'")));
        }));
        using var client = factory.CreateClient();
        using var response = await PostJson(client, Content(SingleRecipientJson), "stale-sender-binding");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", (await ReadBodyAsync<ProblemDto>(response)).Type);
        Assert.Equal(0, await _fixture.ScalarAsync<int>(
            $"SELECT verification_status FROM mailer_sender_identities WHERE id = '{SeededSenderId}'"));
        await AssertNoIntakeRowsAsync();
    }

    private Task<Guid> ReadSenderBindingAsync(Guid messageId) => _fixture.ScalarAsync<Guid>(
        $"SELECT sender_id FROM mailer_message_sender_bindings WHERE message_id = '{messageId}'");

    [Fact]
    public async Task Host_Requires_Exact_Published_Scoped_Template_With_Stored_Declarations()
    {
        await using var context = _fixture.CreateContext();
        var templates = new TemplateStore(context);
        await SeedPublishedTemplateAsync(templates, Scope, "legacy", "Legacy body", null);
        Assert.Equal(TemplateStoreDecision.Created,
            (await templates.CreateDraftWithSchemaAsync(Scope, "draft", 1, "Draft body",
                DateTimeOffset.UtcNow.AddMinutes(-1), TemplateVariableSchema.Empty)).Decision);

        using var factory = CreateFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddScoped<ITemplateVersionReader, ThrowingLegacyTemplateReader>()));
        using var client = factory.CreateClient();
        foreach (var candidate in new[] { ("missing", 1), ("foreign-welcome", 1), ("welcome", 2), ("draft", 1), ("legacy", 1) })
        {
            var (templateId, version) = candidate;
            using var response = await PostJson(client, Content(TemplateJson(templateId, version)), $"template-denied-{templateId}");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("urn:mailer:problem:template-not-found", (await ReadBodyAsync<ProblemDto>(response)).Type);
        }

        await AssertNoIntakeRowsAsync();
    }

    [Fact]
    public async Task Host_Enforces_Required_Variables_And_Accepts_An_Explicit_Empty_Schema()
    {
        using var missing = await PostJson(_client, Content(TemplateJson("welcome", 1, "{}")), "template-missing-required");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        Assert.Equal("urn:mailer:problem:template-render-failed", (await ReadBodyAsync<ProblemDto>(missing)).Type);
        using var unknown = await PostJson(_client, Content(TemplateJson("welcome", 1, """{"name":"Ada","spare":"unused"}""")),
            "template-undeclared-variable");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal("urn:mailer:problem:template-render-failed", (await ReadBodyAsync<ProblemDto>(unknown)).Type);
        await AssertNoIntakeRowsAsync();

        await using var context = _fixture.CreateContext();
        await SeedPublishedTemplateAsync(new TemplateStore(context), Scope, "empty", "No variables", TemplateVariableSchema.Empty);
        using var accepted = await PostJson(_client, Content(TemplateJson("empty", 1, "{}")), "template-explicit-empty");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(1, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task Corrupt_Template_Schema_Fails_Single_And_Batch_Intake_Before_Any_Write()
    {
        await using var context = _fixture.CreateContext();
        var templates = new TemplateStore(context);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.Equal(TemplateStoreDecision.Created,
            (await templates.CreateDraftAsync(Scope, "corrupt", 1, "Hello {{name}}", now.AddMinutes(-2))).Decision);
        await _fixture.ExecuteAsync("""
            UPDATE mailer_templates SET variable_schema = '[{"Name":"name","Type":0,"MaxLength":24}]'::jsonb
            WHERE tenant_id = 'acme' AND app_id = 'billing' AND stream_id = 'transactional'
              AND template_id = 'corrupt' AND version = 1;
            """);
        Assert.Equal(TemplateStoreDecision.Published,
            (await templates.PublishAsync(Scope, "corrupt", 1, "fixture-reviewer", now)).Decision);

        string wireMessage = TemplateJson("corrupt", 1);
        using var single = await PostJson(_client, Content(wireMessage), "template-corrupt-single");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, single.StatusCode);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", (await ReadBodyAsync<ProblemDto>(single)).Type);

        using var batchRequest = new HttpRequestMessage(HttpMethod.Post, BatchEndpoints.Path)
        {
            Content = Content($$"""{"items":[{"itemKey":"template-corrupt-batch","message":{{wireMessage}}}]}""")
        };
        batchRequest.Headers.Add("X-Api-Key", RawApiKey);
        using var batch = await _client.SendAsync(batchRequest);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, batch.StatusCode);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", (await ReadBodyAsync<ProblemDto>(batch)).Type);
        await AssertNoIntakeRowsAsync();
    }

    private async Task AssertNoIntakeRowsAsync()
    {
        foreach (string table in new[] { "mailer_messages", "mailer_recipients", "mailer_outbox", "mailer_idempotency",
            "mailer_message_sender_bindings", "mailer_rendered_payloads",
            "mailer_quota_reservations", "mailer_quota_counters" })
        {
            Assert.Equal(0, await CountAsync(table));
        }
    }

    private static async Task SeedPublishedTemplateAsync(
        TemplateStore store, Scope scope, string templateId, string content, TemplateVariableSchema? schema)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var draft = schema is null
            ? await store.CreateDraftAsync(scope, templateId, 1, content, now.AddMinutes(-2))
            : await store.CreateDraftWithSchemaAsync(scope, templateId, 1, content, now.AddMinutes(-2), schema);
        Assert.Equal(TemplateStoreDecision.Created, draft.Decision);
        Assert.Equal(TemplateStoreDecision.Published,
            (await store.PublishAsync(scope, templateId, 1, "fixture-reviewer", now)).Decision);
    }

    private static string TemplateJson(string templateId, int version, string variables = """{"name":"Ada"}""") => $$"""
        {"senderIdentityId":"{{SeededSenderId}}","recipients":[{"address":"ada@invalid.test"}],"templateId":"{{templateId}}","templateVersion":{{version}},"variables":{{variables}} }
        """;

    [Fact]
    public async Task Host_Does_Not_Enable_PostgreSql_Intake_From_A_Connection_Alone()
    {
        using var factory = CreateFactory(postgresEnabled: false);
        using var client = factory.CreateClient();
        using var response = await PostJson(client, Content(SingleRecipientJson), "host-no-pg-opt-in");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_quota_counters"));
    }

    [Theory]
    [InlineData("", "2")]
    [InlineData("not a connection string", "2")]
    [InlineData("Host=192.0.2.10;Database=mailer_test", "2")]
    [InlineData("Host=127.0.0.1,192.0.2.10;Database=mailer_test", "2")]
    [InlineData("Host=127.0.0.1;Database=mailer_test", "0")]
    [InlineData("Host=127.0.0.1;Database=mailer_test", "")]
    public void Host_With_Invalid_PostgreSql_Intake_Config_Refuses_Startup(string connection, string quotaLimit)
    {
        using var factory = CreateFactory(connection: connection, quotaLimit: quotaLimit);

        var error = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
        Assert.StartsWith("Local PostgreSQL intake", error.Message, StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
        public async Task Host_With_Failing_Durable_Store_Fails_Closed_On_Intake_And_Commits_Nothing()
        {
            using var factory = CreateFactory().WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    // Replace the authorized store with a fail-closed stub: the endpoint must return a
                    // typed 503 and commit nothing, never a 202.
                    services.AddScoped<IIntakeStore>(_ => new ThrowingIntakeStore());
                });
            });

            using var client = factory.CreateClient();

            using var response = await PostJson(
                client,
                Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
                "key-intake-failing-store");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

            ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
            Assert.Equal("urn:mailer:problem:precommit-unavailable", problem.Type);
            Assert.Equal(503, problem.Status);

            Assert.Equal(0, await CountAsync("mailer_messages"));
            Assert.Equal(0, await CountAsync("mailer_idempotency"));
            Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
            Assert.Equal(0, await CountAsync("mailer_quota_counters"));
    }

    private WebApplicationFactory<Program> CreateFactory(
        bool postgresEnabled = true, string? connection = null, string quotaLimit = "2",
        bool protectSnapshots = false, IDataProtectionProvider? snapshotProvider = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Mailer:Intake:LocalPostgreSqlEnabled", postgresEnabled ? "true" : "false");
            builder.UseSetting("ConnectionStrings:MailerIntake", connection ?? _fixture.ConnectionString);
            builder.UseSetting("Mailer:Intake:LocalQuotaLimit", quotaLimit);
            builder.UseSetting("Mailer:Intake:LocalProtectedSnapshotsEnabled", protectSnapshots ? "true" : "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    ApiCredential.Create(CredentialId, Scope, RawApiKey),
                    ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));

                if (snapshotProvider is not null)
                {
                    services.AddKeyedSingleton<IDataProtectionProvider>("mailer-render-snapshots", snapshotProvider);
                }

                if (!postgresEnabled)
                {
                    services.AddScoped<ITemplateVersionReader>(_ =>
                        new FakeTemplateReader(NameSchema, PublishTemplate(Scope, "welcome", 1, "Hello {{name}}")));
                    services.AddSingleton<ISenderIdentityLookup>(new FakeSenderLookup(
                        (SeededSenderId, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim"))));
                }
            });
        });

    private static StringContent Content(string json) => new(json, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> PostJson(
        HttpClient client,
        StringContent content,
        string idempotencyKey,
        string? apiKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages") { Content = content };
        request.Headers.Add("X-Api-Key", apiKey ?? RawApiKey);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static string ForeignIntakeJson() =>
        JsonSerializer.Serialize(
            new MessageIntakeDto
            {
                SenderIdentityId = ForeignSenderId,
                Recipients = [new MessageRecipientDto { Address = "dave@invalid.test" }],
                TemplateId = "foreign-welcome",
                TemplateVersion = 1,
                Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "Dave" }
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<T> ReadBodyAsync<T>(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException($"The response body was not valid {typeof(T).Name}: {json}");
    }

    private async Task<long> CountAsync(string where) => await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    private static void AssertNoProviderIdentifiers(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    string lowered = property.Name.ToLowerInvariant();
                    foreach (string forbidden in new[]
                    {
                        "provider", "receipt", "attempt", "mailgun", "sendgrid", "postmark",
                        "accesskey", "secret", "apikey", "credential", "signature", "aws"
                    })
                    {
                        Assert.False(
                            lowered.Contains(forbidden, StringComparison.Ordinal),
                            $"Forbidden provider/transport field name '{property.Name}' at {path} (matched '{forbidden}').");
                    }

                    AssertNoProviderIdentifiers(property.Value, $"{path}.{property.Name}");
                }

                break;

            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    AssertNoProviderIdentifiers(item, $"{path}[{index}]");
                    index++;
                }

                break;
        }
    }

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _credentials = credentials.ToDictionary(credential => credential.KeyHash, StringComparer.Ordinal);

        public ApiCredential? FindByPresentedKey(string? presentedKey)
        {
            if (string.IsNullOrEmpty(presentedKey))
            {
                return null;
            }

            string digest = ApiCredential.ComputeKeyHash(presentedKey);
            return _credentials.TryGetValue(digest, out ApiCredential? credential) ? credential : null;
        }
    }

    private sealed class FakeSenderLookup : ISenderIdentityLookup
    {
        private readonly Dictionary<string, SenderIdentity> _identities = new(StringComparer.Ordinal);

        public FakeSenderLookup(params (string Key, SenderIdentity Identity)[] identities)
        {
            foreach ((string key, SenderIdentity identity) in identities)
            {
                _identities[key] = identity;
            }
        }

        public bool TryGet(string? senderIdentityId, out SenderIdentity identity)
        {
            if (senderIdentityId is not null && _identities.TryGetValue(senderIdentityId, out SenderIdentity found))
            {
                identity = found;
                return true;
            }

            identity = default;
            return false;
        }
    }

    private sealed class FakeTemplateReader : ITemplateVersionReader
    {
        private readonly Dictionary<(string Id, int Version), TemplateVersion> _published;
        private readonly TemplateVariableSchema _schema;

        public FakeTemplateReader(TemplateVariableSchema schema, params TemplateVersion[] published)
        {
            _published = published.ToDictionary(version => (version.Template.TemplateId, version.Version));
            _schema = schema;
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_published.GetValueOrDefault((templateId, templateVersion)));

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_published.ContainsKey((templateId, templateVersion)) ? _schema : null);
    }

    private sealed class ThrowingLegacyTemplateReader : ITemplateVersionReader
    {
        public Task<TemplateVersion?> GetPublishedVersionAsync(string templateId, int templateVersion,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Durable template misses must not fall back to the legacy reader.");

        public Task<TemplateVariableSchema?> GetSchemaAsync(string templateId, int templateVersion,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Durable template declarations must use the same stored row.");
    }

    private sealed class RevokingSenderReader(IScopedSenderIdentityReader reader, Func<Task> revoke) : IScopedSenderIdentityReader
    {
        public async Task<SenderIdentity?> FindVerifiedAsync(Scope scope, string senderIdentityId, CancellationToken cancellationToken)
        {
            SenderIdentity? sender = await reader.FindVerifiedAsync(scope, senderIdentityId, cancellationToken);
            if (sender is not null)
            {
                await revoke();
            }

            return sender;
        }
    }

    private static TemplateVersion PublishTemplate(Scope scope, string templateId, int version, string content)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
        TemplateDefinition definition = TemplateDefinition.Create(templateId, scope, now);
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, version, content, now.AddMinutes(-5));
        return TemplateVersion.Publish(draft, "admin", scope, now.AddMinutes(-4));
    }

    private sealed class ThrowingIntakeStore : IIntakeStore
    {
        public Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Injected durable-store failure.");
    }

    private sealed class ThrowingSenderLookup : ISenderIdentityLookup
    {
        public bool TryGet(string? senderIdentityId, out SenderIdentity identity) =>
            throw new InvalidOperationException("The enabled database intake path must not use the synchronous lookup.");
    }

    private sealed record ProblemDto(
            string Type,
            string Title,
            int Status,
            string Detail,
            string Instance,
            DateTimeOffset Timestamp);
}
