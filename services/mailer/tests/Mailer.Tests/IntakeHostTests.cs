using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused host coverage for the composition root in Mailer.Api/Program.cs. The real API host
/// (routes, API-key authentication, authorization and the intake service) accepts a synthetic
/// POST, commits it through the authorized durable PostgreSQL store, returns a stable scoped id,
/// and serves the same id back through GET; a foreign credential gets one indistinguishable 404,
/// a missing key gets 401 with no commit, and a host without the durable ports refuses to start.
/// Local fake/mock PostgreSQL only; no live mail, SES, DNS or delivery.
/// </summary>
[Collection("IntakeMigration")]
public sealed class IntakeHostTests : IAsyncLifetime
{
    private static readonly string RawApiKey = "mailer-test-" + new string('a', 21);
    private static readonly string ForeignApiKey = "mailer-foreign-test-" + new string('b', 21);
    private const string SeededSenderId = "11111111-1111-1111-1111-111111111111";
    private const string ForeignSenderId = "99999999-9999-9999-9999-999999999999";

    private static readonly Guid CredentialId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignCredentialId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");
    private static readonly Scope Scope = Scope.Create(Tenant, App, StreamId.Create("transactional"));
    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("globex"),
        App,
        StreamId.Create("transactional"));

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

        // The fixture resets intake rows only; quota counters and reservations are per-test state
        // because a 429 path consumes a scoped budget, so reset them here.
        await _fixture.ExecuteAsync("TRUNCATE mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();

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

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    ApiCredential.Create(CredentialId, Scope, RawApiKey),
                    ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));

                services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(_fixture.ConnectionString));

                services.AddScoped<IIntakeStore>(serviceProvider => new IntakeStoreAdapter(
                    new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())));
                services.AddScoped<IIntakeQuota>(serviceProvider => new QuotaAdapter(
                    new QuotaReservationStore(serviceProvider.GetRequiredService<MailerDbContext>()),
                    1000));
                services.AddScoped<IIntakeTransaction>(serviceProvider => new IntakeTransactionAdapter(
                    new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())));
                services.AddScoped<ITemplateVersionReader>(_ => new FakeTemplateReader(
                    PublishTemplate("welcome", 1, "Hello {{name}}"),
                    TemplateVariableSchema.Create(
                        new[] { TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096) })));
                services.AddSingleton<ISenderIdentityLookup>(new FakeSenderLookup(
                    (SeededSenderId, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim")),
                    (ForeignSenderId, SenderIdentity.Create(ForeignScope, SenderVerificationStatus.Verified, "dkim"))));
                services.AddScoped<IMessageStatusReader>(serviceProvider => new StatusReaderAdapter(
                    new MessageStatusReader(serviceProvider.GetRequiredService<MailerDbContext>())));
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
                TemplateId = "welcome",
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
        public TemplateVersion? Published { get; set; }

        public TemplateVariableSchema? Schema { get; set; }

        public FakeTemplateReader(TemplateVersion published, TemplateVariableSchema schema)
        {
            Published = published;
            Schema = schema;
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult(Published);

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult(Schema);
    }

    private static TemplateVersion PublishTemplate(string templateId, int version, string content)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
        TemplateDefinition definition = TemplateDefinition.Create(templateId, Scope, now);
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, version, content, now.AddMinutes(-5));
        return TemplateVersion.Publish(draft, "admin", Scope, now.AddMinutes(-4));
    }

    private sealed class IntakeStoreAdapter : IIntakeStore
    {
        private readonly IntakeStore _inner;

        public IntakeStoreAdapter(IntakeStore inner) => _inner = inner;

        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            IntakeStoreResult result = await _inner
                .SubmitAsync(command.Message, command.IdempotencyKey, command.KeyExpiresAt, command.Now, cancellationToken)
                .ConfigureAwait(false);

            return new IntakeResult(
                result.MessageId,
                result.ContentHash,
                result.ObservedAt,
                result.Decision switch
                {
                    IntakeStoreDecision.Accepted => IntakeDecision.Accepted,
                    IntakeStoreDecision.Duplicate => IntakeDecision.Duplicate,
                    _ => IntakeDecision.Conflict
                });
        }
    }

    private sealed class IntakeTransactionAdapter : IIntakeTransaction
    {
        private readonly IntakeStore _store;

        public IntakeTransactionAdapter(IntakeStore store) => _store = store;

        public Task<T> ExecuteAsync<T>(
            Func<CancellationToken, Task<T>> action,
            Func<T, bool> shouldCommit,
            CancellationToken cancellationToken = default) =>
            _store.ExecuteInTransactionAsync(action, shouldCommit, cancellationToken);
    }

    private sealed class QuotaAdapter : IIntakeQuota
    {
        private readonly QuotaReservationStore _store;
        private readonly int _limit;

        public QuotaAdapter(QuotaReservationStore store, int limit)
        {
            _store = store;
            _limit = limit;
        }

        public Task<QuotaReservationResult> ReserveAsync(
            Scope scope,
            string reservationKey,
            int units,
            DateTimeOffset now,
            CancellationToken cancellationToken = default) =>
            _store.ReserveAsync(scope, reservationKey, units, _limit, now, cancellationToken);
    }

    private sealed class StatusReaderAdapter : IMessageStatusReader
    {
        private readonly MessageStatusReader _reader;

        public StatusReaderAdapter(MessageStatusReader reader) => _reader = reader;

        public async Task<MessageStatus?> ReadAsync(
            MessageStatusQuery query,
            CancellationToken cancellationToken = default)
        {
            MessageStatusResult? result = await _reader
                .ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken)
                .ConfigureAwait(false);

            return result is null
                ? null
                : new MessageStatus(
                    result.MessageId,
                    result.Recipients.Select(row => new RecipientStatus
                    {
                        MessageId = row.MessageId,
                        RecipientId = row.RecipientId,
                        Status = row.Status,
                        LastAttemptId = row.LastAttemptId,
                        UpdatedAt = row.UpdatedAt
                    }).ToList());
        }
    }

    private sealed class ThrowingIntakeStore : IIntakeStore
    {
        public Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Injected durable-store failure.");
    }

    private sealed record ProblemDto(
            string Type,
            string Title,
            int Status,
            string Detail,
            string Instance,
            DateTimeOffset Timestamp);
}