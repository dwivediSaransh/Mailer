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
using Mailer.Transport.Fake;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused HTTP coverage for POST /v1/messages and its typed errors: a 202 only after the durable
/// commit (message, recipients, pending outbox rows, idempotency record and quota reservation), a
/// same-key replay returning the original message without a second commit, a 409 for a changed
/// payload, 400/401/403/413/429/503 with problem+json and no acknowledgment, and zero transport
/// traffic in the request path (the fake transport must stay empty; only the worker may dispatch).
///
/// The host is a real ASP.NET Core request pipeline on the test server with the real API key
/// authentication handler, the real scoped intake store and quota reservation over the versioned
/// PostgreSQL schema, the real status reader, and the endpoint mapping under test. Templates are
/// faked because the applied 003 schema has no template tables and no persistence template reader
/// exists; the sender lookup is faked over the fixture's seeded scope because no persistence
/// sender lookup implementation exists either. No live mail, SES or real recipient is involved.
/// </summary>
[Collection("IntakeMigration")]
public sealed class MessageIntakeEndpointTests : IAsyncLifetime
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

    private static readonly DateTimeOffset KeyRetention = DateTimeOffset.UtcNow.AddHours(24);

    private readonly IntakeMigrationFixture _fixture;

    private Harness _harness = null!;

    public MessageIntakeEndpointTests(IntakeMigrationFixture fixture) => _fixture = fixture;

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
        // because the 429 path consumes a scoped budget, so reset them here.
        await _fixture.ExecuteAsync("TRUNCATE mailer_quota_reservations, mailer_quota_counters;");

        await _fixture.ResetAsync();
        _harness = Harness.Create(_fixture, new HarnessOptions());
    }

    public async Task DisposeAsync() => await _harness.DisposeAsync();

    [Fact]
    public async Task Post_Valid_Intake_Commits_Atomically_And_Returns_202_With_Persisted_Recipient_Ids()
    {
        using var response = await PostJson(
            _harness.Client,
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"},{"address":"bob@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
            "key-intake-202");

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        MessageAcceptedDto accepted = await ReadBodyAsync<MessageAcceptedDto>(response);
        Assert.NotEqual(Guid.Empty, Guid.Parse(accepted.MessageId));
        Assert.Equal("queued", accepted.Status);
        Assert.Equal(2, accepted.RecipientIds.Count);
        Assert.False(string.IsNullOrWhiteSpace(accepted.AcceptedAt.ToString("O")));

        // The committed rows: one message, two recipients, two pending dispatches, one key, one
        // two-unit reservation. The 202 is only returned after this commit completed.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_outbox WHERE state <> 0"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        string[] persistedRecipientIds = await RecipientIdsAsync();
        Assert.Equal(accepted.RecipientIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            persistedRecipientIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());

        // Zero external send in the request path: the commit only queued dispatches.
        Assert.Empty(_harness.Transport.ReceivedRequests);
        Assert.Empty(_harness.Transport.Captures);
    }

    [Fact]
    public async Task Post_Same_Key_And_Same_Content_Replays_To_The_Same_Message_And_Commits_Nothing_New()
    {
        string body = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""";

        using var first = await PostJson(_harness.Client, Content(body), "key-intake-replay");
        using var second = await PostJson(_harness.Client, Content(body), "key-intake-replay");

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);

        MessageAcceptedDto firstBody = await ReadBodyAsync<MessageAcceptedDto>(first);
        MessageAcceptedDto secondBody = await ReadBodyAsync<MessageAcceptedDto>(second);

        Assert.Equal(firstBody.MessageId, secondBody.MessageId);
        Assert.Equal(firstBody.Status, secondBody.Status);
        Assert.Equal(
            firstBody.RecipientIds.OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            secondBody.RecipientIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());

        // The replay is a duplicate: no new message, recipient, dispatch, key or reservation.
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_recipients"));
        Assert.Equal(1, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(1, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
        Assert.Empty(_harness.Transport.ReceivedRequests);
    }

    [Fact]
    public async Task Post_Same_Key_With_Different_Content_Returns_409_And_Commits_Nothing()
    {
        string firstBody = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""";
        string conflictBody = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Grace"}}""";

        using var accepted = await PostJson(_harness.Client, Content(firstBody), "key-intake-409");
        using var conflict = await PostJson(_harness.Client, Content(conflictBody), "key-intake-409");

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("application/problem+json", conflict.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(conflict);
        Assert.Equal("urn:mailer:problem:idempotency-conflict", problem.Type);
        Assert.Equal(409, problem.Status);
        Assert.Contains("no new message", problem.Detail, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Empty(_harness.Transport.ReceivedRequests);
    }

    [Fact]
    public async Task Post_Without_An_Idempotency_Key_Returns_400_Problem_And_Commits_Nothing()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages");
        request.Headers.Add("X-Api-Key", RawApiKey);
        request.Content = Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""");
        using var response = await _harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:invalid-request", problem.Type);
        Assert.Equal(400, problem.Status);

        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
    }

    [Fact]
    public async Task Post_With_Malformed_Json_Returns_400_Problem_And_Commits_Nothing()
    {
        using var response = await PostJson(
            _harness.Client,
            new StringContent("{not-json", Encoding.UTF8, "application/json"),
            "key-intake-bad-json");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:invalid-request", problem.Type);
        Assert.Equal(400, problem.Status);

        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task Post_With_A_Malformed_Idempotency_Key_Returns_400_And_Commits_Nothing()
    {
        using var response = await PostJson(
            _harness.Client,
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
            "bad key with spaces");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:invalid-request", problem.Type);
        Assert.Equal(400, problem.Status);
        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task Post_Without_A_Credential_Returns_401_And_With_A_Malformed_Key_Returns_401()
    {
        using var missing = await _harness.Client.PostAsync(
            "/v1/messages",
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""));
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        using var malformed = new HttpRequestMessage(HttpMethod.Post, "/v1/messages");
        malformed.Headers.Add("X-Api-Key", "not-a-real-key");
        malformed.Content = Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""");
        using var malformedResponse = await _harness.Client.SendAsync(malformed);
        Assert.Equal(HttpStatusCode.Unauthorized, malformedResponse.StatusCode);

        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task Post_With_A_Foreigner_Sender_Returns_403_Forbidden_Sender_And_Commits_Nothing()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages");
        request.Headers.Add("X-Api-Key", RawApiKey);
        request.Headers.Add("Idempotency-Key", "key-intake-403");
        request.Content = Content(IntakeJson(ForeignSenderId, "Ada", "ada@invalid.test"));

        using var response = await _harness.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:forbidden-sender", problem.Type);
        Assert.Equal(403, problem.Status);

        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
        Assert.Empty(_harness.Transport.ReceivedRequests);
    }

    [Fact]
    public async Task Post_With_Missing_Recipients_Returns_400_And_Commits_Nothing()
    {
        using var response = await PostJson(
            _harness.Client,
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
            "key-intake-empty");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:invalid-request", problem.Type);
        Assert.Equal(400, problem.Status);
        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task Post_With_Too_Many_Recipients_Returns_400_Recipient_Limit_Exceeded_And_Commits_Nothing()
    {
        string[] manyAddresses = Enumerable.Range(0, 11).Select(index => $"u{index}@invalid.test").ToArray();
        string body = IntakeJson(SeededSenderId, "Ada", manyAddresses);

        using var response = await PostJson(_harness.Client, Content(body), "key-intake-many");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:recipient-limit-exceeded", problem.Type);
        Assert.Equal(400, problem.Status);
        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
    }

    [Fact]
    public async Task Post_When_Quota_Is_Exhausted_Returns_429_With_Retry_After_And_No_New_Commit()
    {
        await using var limited = Harness.Create(_fixture, new HarnessOptions(quotaLimit: 1));

        string first = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}""";
        string second = """{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"bob@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Grace"}}""";

        using var accepted = await PostJson(limited.Client, Content(first), "key-quota-first");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        using var denied = await PostJson(limited.Client, Content(second), "key-quota-second");
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.NotNull(denied.Headers.RetryAfter);
        Assert.Equal(30, denied.Headers.RetryAfter!.Delta?.TotalSeconds);
        Assert.Equal("application/problem+json", denied.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(denied);
        Assert.Equal("urn:mailer:problem:rate-limited", problem.Type);
        Assert.Equal(429, problem.Status);

        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Empty(limited.Transport.ReceivedRequests);
    }

    [Fact]
    public async Task Post_When_The_Canonical_Body_Exceeds_The_Policy_Limit_Returns_413_And_Commits_Nothing()
    {
        await using var small = Harness.Create(
            _fixture,
            new HarnessOptions(new IntakeLimits(maxBodyBytes: 1024)));

        string largeName = new string('a', 2000);
        string body = IntakeJson(
            SeededSenderId,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = largeName },
            "ada@invalid.test");

        using var response = await PostJson(small.Client, Content(body), "key-intake-413");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:payload-too-large", problem.Type);
        Assert.Equal(413, problem.Status);

        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
    }

    [Fact]
    public async Task Post_When_The_Commit_Fails_Returns_503_And_Never_Acknowledges()
    {
        _harness.FailCommitKey = "key-intake-503";

        using var response = await PostJson(
            _harness.Client,
            Content("""{"senderIdentityId":"11111111-1111-1111-1111-111111111111","recipients":[{"address":"ada@invalid.test"}],"templateId":"welcome","templateVersion":1,"variables":{"name":"Ada"}}"""),
            "key-intake-503");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(response);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", problem.Type);
        Assert.Equal(503, problem.Status);

        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_recipients"));
        Assert.Equal(0, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
        Assert.Empty(_harness.Transport.ReceivedRequests);
    }

    private static StringContent Content(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> PostJson(
        HttpClient client,
        StringContent content,
        string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages") { Content = content };
        request.Headers.Add("X-Api-Key", RawApiKey);
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return client.SendAsync(request);
    }

    private static string IntakeJson(
        string senderIdentityId,
        string name,
        params string[] addresses) =>
        IntakeJson(
            senderIdentityId,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = name },
            addresses);

    private static string IntakeJson(
        string senderIdentityId,
        IReadOnlyDictionary<string, string> variables,
        params string[] addresses) =>
        JsonSerializer.Serialize(
            new MessageIntakeDto
            {
                SenderIdentityId = senderIdentityId,
                Recipients = addresses.Select(address => new MessageRecipientDto { Address = address }).ToList(),
                TemplateId = "welcome",
                TemplateVersion = 1,
                Variables = new Dictionary<string, string>(variables, StringComparer.Ordinal)
            },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<T> ReadBodyAsync<T>(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException($"The response body was not valid {typeof(T).Name}: {json}");
    }

    private async Task<long> CountAsync(string where) => await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {where}");

    private async Task<string[]> RecipientIdsAsync()
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT id::text FROM mailer_recipients ORDER BY sequence",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetString(0));
        }

        return ids.ToArray();
    }

    /// <summary>
    /// The real application host for one test: authentication, the real persistence adapters and
    /// the endpoint mapping under test, with scripted template/sender fakes and optional failure
    /// injection. No transport is registered for dispatch; the fake is only a tripwire.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly CommitFailureSwitch _failure;

        private Harness(
            WebApplication application,
            HttpClient client,
            FakeEmailTransport transport,
            CommitFailureSwitch failure)
        {
            Application = application;
            Client = client;
            Transport = transport;
            _failure = failure;
        }

        public WebApplication Application { get; }

        public HttpClient Client { get; }

        public FakeEmailTransport Transport { get; }

        /// <summary>When set, the intake store throws for that idempotency key to simulate a pre-commit failure.</summary>
        public string? FailCommitKey
        {
            get => _failure.Key;
            set => _failure.Key = value;
        }

        public static Harness Create(IntakeMigrationFixture fixture, HarnessOptions options)
        {
            var senders = new FakeSenderLookup();
            senders.Add(SeededSenderId, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim"));
            senders.Add(ForeignSenderId, SenderIdentity.Create(ForeignScope, SenderVerificationStatus.Verified, "dkim"));

            var templates = new FakeTemplateReader(
                PublishTemplate("welcome", 1, "Hello {{name}}"),
                TemplateVariableSchema.Create(
                    new[] { TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096) }));

            var transport = new FakeEmailTransport();
            var failure = new CommitFailureSwitch();

            var builder = WebApplication.CreateBuilder();
            builder.Services
                .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
                .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                    ApiKeyAuthenticationOptions.DefaultSchemeName,
                    _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                ApiCredential.Create(CredentialId, Scope, RawApiKey),
                ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));

            builder.Services.AddDbContext<MailerDbContext>(context => context.UseNpgsql(fixture.ConnectionString));
            builder.Services.AddSingleton(failure);
            builder.Services.AddScoped<IIntakeStore>(serviceProvider => new DecoratingIntakeStore(
                new IntakeStoreAdapter(new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())),
                failure));
            builder.Services.AddScoped<IIntakeQuota>(serviceProvider => new QuotaAdapter(
                new QuotaReservationStore(serviceProvider.GetRequiredService<MailerDbContext>()),
                options.QuotaLimit));
            builder.Services.AddScoped<ITemplateVersionReader>(_ => templates);
            builder.Services.AddSingleton(new RenderSnapshotService());
            builder.Services.AddScoped<IMessageStatusReader>(serviceProvider => new StatusReaderAdapter(
                new MessageStatusReader(serviceProvider.GetRequiredService<MailerDbContext>())));
            builder.Services.AddScoped<MessageIntakeService>(serviceProvider => new MessageIntakeService(
                senders,
                serviceProvider.GetRequiredService<IIntakeStore>(),
                serviceProvider.GetRequiredService<IIntakeQuota>(),
                serviceProvider.GetRequiredService<ITemplateVersionReader>(),
                serviceProvider.GetRequiredService<RenderSnapshotService>(),
                options.Limits,
                RecipientValidationMode.Local));

            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

            WebApplication application = builder.Build();
            application.MapMessageIntakeEndpoints();
            application.StartAsync().GetAwaiter().GetResult();

            string baseUrl = application.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            return new Harness(application, new HttpClient { BaseAddress = new Uri(baseUrl) }, transport, failure);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();

            await Application.DisposeAsync();
        }
    }

    private sealed class HarnessOptions
    {
        public HarnessOptions(IntakeLimits? limits = null, int quotaLimit = 1000)
        {
            Limits = limits ?? IntakeLimits.Default;
            QuotaLimit = quotaLimit;
        }

        public IntakeLimits Limits { get; }

        public int QuotaLimit { get; }
    }

    private sealed class CommitFailureSwitch
    {
        public string? Key { get; set; }
    }

    private sealed class DecoratingIntakeStore : IIntakeStore
    {
        private readonly IIntakeStore _inner;
        private readonly CommitFailureSwitch _failure;

        public DecoratingIntakeStore(IIntakeStore inner, CommitFailureSwitch failure)
        {
            _inner = inner;
            _failure = failure;
        }

        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            if (string.Equals(command.IdempotencyKey, _failure.Key, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Injected pre-commit failure.");
            }

            return await _inner.SubmitAsync(command, cancellationToken).ConfigureAwait(false);
        }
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

        public void Add(string key, SenderIdentity identity) => _identities[key] = identity;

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

    private sealed record ProblemDto(
        string Type,
        string Title,
        int Status,
        string Detail,
        string Instance,
        DateTimeOffset Timestamp);
}
