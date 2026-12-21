using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mailer.Api.Security;
using Mailer.Application.Intake;
using Mailer.Application.Security;
using Mailer.Application.Status;
using Mailer.Contracts;
using Mailer.Domain.Messages;
using Mailer.Domain.Security;
using Mailer.Api.Endpoints;
using Mailer.Domain.Tenancy;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests.Fixtures;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused HTTP coverage for GET /v1/messages/{messageId}: a missing or invalid key is 401, a
/// credential's own scope reads the message with per-recipient typed state, a foreign credential
/// gets one indistinguishable 404, an unknown or malformed id gets the same 404, and the body
/// carries no address, provider value, transport receipt or diagnostic text. The host is a real
/// ASP.NET Core request pipeline on the test server with the real API key authentication handler,
/// the real scoped status reader over the versioned PostgreSQL schema, and the endpoint mapping
/// under test; no live mail, SES or real recipient is involved.
/// </summary>
[Collection("IntakeMigration")]
public sealed class StatusEndpointTests : IAsyncLifetime
{
    private const string RawApiKey = "test_key_01J8Z3K4Q5R6S7T8V9W0X1Y2";
    private const string ForeignApiKey = "test_key_foreign_01J8Z3K4Q5R6S7T8V9W0X1Y3";

    private static readonly Guid CredentialId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid ForeignCredentialId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset KeyExpiresAt = CreatedAt.AddHours(24);
    private static readonly DateTimeOffset ExpiresAt = CreatedAt.AddHours(1);

    private static readonly TenantId Tenant = TenantId.Create("acme");
    private static readonly AppId App = AppId.Create("billing");
    private static readonly Scope Scope = Scope.Create(Tenant, App, StreamId.Create("transactional"));
    private static readonly Scope ForeignScope = Scope.Create(
        TenantId.Create("globex"),
        App,
        StreamId.Create("transactional"));

    private static readonly string[] ForbiddenKeyTokens =
    [
        "provider",
        "receipt",
        "attempt",
        "mailgun",
        "sendgrid",
        "postmark",
        "accesskey",
        "secret",
        "apikey",
        "credential",
        "signature",
        "aws"
    ];

    private readonly IntakeMigrationFixture _fixture;

    private WebApplication? _app;
    private HttpClient _client = null!;

    public StatusEndpointTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        var builder = WebApplication.CreateBuilder();

        // The same handler and header the composition root is expected to register; the test host
        // supplies the credential lookup so the endpoint can be exercised without a database of keys.
        builder.Services
            .AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationOptions.DefaultSchemeName,
                _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
            ApiCredential.Create(CredentialId, Scope, RawApiKey),
            ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));
        builder.Services.AddScoped(_ => _fixture.CreateContext());
        builder.Services.AddScoped<IMessageStatusReader>(serviceProvider =>
            new StatusReaderAdapter(new MessageStatusReader(serviceProvider.GetRequiredService<MailerDbContext>())));

        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");

        _app = builder.Build();
        _app.MapMessageStatusEndpoints();
        await _app.StartAsync();

        string baseUrl = _app.Services
            .GetRequiredService<IServer>()
            .Features
            .Get<IServerAddressesFeature>()!
            .Addresses
            .First();
        _client = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();

        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Get_Without_A_Credential_Returns_401()
    {
        using var response = await _client.GetAsync($"/v1/messages/{Guid.NewGuid():D}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Get_With_A_Malformed_Key_Returns_401()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{Guid.NewGuid():D}");
        request.Headers.Add("X-Api-Key", "not-a-real-key");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Get_With_A_Valid_Credential_Returns_Scoped_Status_Without_Provider_Identifiers()
    {
        var message = await SubmitMessageAsync("alice@invalid.test", "bob@invalid.test", "carol@invalid.test");
        await SetDispatchStateAsync(message.Id, message.Recipients[0].Id, OutboxState.Sent);
        await SetDispatchStateAsync(message.Id, message.Recipients[1].Id, OutboxState.InProgress);
        await SetDispatchStateAsync(message.Id, message.Recipients[2].Id, OutboxState.Failed);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{message.Id:D}");
        request.Headers.Add("X-Api-Key", RawApiKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        string json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(message.Id.ToString("D"), root.GetProperty("messageId").GetString());

        var recipients = root.GetProperty("recipients");
        Assert.Equal(3, recipients.GetArrayLength());

        string[] expectedRecipientIds =
        [
            message.Recipients[0].Id.ToString("D"),
            message.Recipients[1].Id.ToString("D"),
            message.Recipients[2].Id.ToString("D")
        ];
        string[] actualRecipientIds = recipients
            .EnumerateArray()
            .Select(recipient => recipient.GetProperty("recipientId").GetString())
            .ToArray()!;

        Assert.Equal(expectedRecipientIds, actualRecipientIds);
        Assert.Equal("accepted_by_transport", recipients[0].GetProperty("status").GetString());
        Assert.Equal("leased", recipients[1].GetProperty("status").GetString());
        Assert.Equal("not_accepted_transient", recipients[2].GetProperty("status").GetString());

        Assert.True(recipients[0].TryGetProperty("updatedAt", out var updatedAt));
        Assert.False(string.IsNullOrWhiteSpace(updatedAt.GetString()));

        // The payload is identifiers and normalized state only: no address, provider value,
        // transport receipt, attempt id or diagnostic text, checked by walking every JSON key.
        foreach (string address in new[] { "alice@invalid.test", "bob@invalid.test", "carol@invalid.test" })
        {
            Assert.DoesNotContain(address, json, StringComparison.OrdinalIgnoreCase);
        }

        AssertNoProviderIdentifiers(root, "body");
        Assert.DoesNotContain("SELECT", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exception", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Get_With_A_Foreign_Credential_Returns_Indistinguishable_404_Without_Leaking_State()
    {
        var message = await SubmitMessageAsync("alice@invalid.test");
        await SetDispatchStateAsync(message.Id, message.Recipients[0].Id, OutboxState.Sent);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{message.Id:D}");
        request.Headers.Add("X-Api-Key", ForeignApiKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        string json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("urn:mailer:problem:not-found", root.GetProperty("type").GetString());
        Assert.Equal(404, root.GetProperty("status").GetInt32());
        Assert.Equal("Not found", root.GetProperty("title").GetString());
        Assert.DoesNotContain("accepted_by_transport", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(message.Recipients[0].Id.ToString("D"), json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Get_For_An_Unknown_Message_In_Scope_Returns_404()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{Guid.NewGuid():D}");
        request.Headers.Add("X-Api-Key", RawApiKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("urn:mailer:problem:not-found", document.RootElement.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Get_With_A_Malformed_Message_Id_Returns_404_Not_A_Bad_Request()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/messages/not-a-guid");
        request.Headers.Add("X-Api-Key", RawApiKey);

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("urn:mailer:problem:not-found", document.RootElement.GetProperty("type").GetString());
    }

    private async Task<Message> SubmitMessageAsync(params string[] addresses)
    {
        await using var context = _fixture.CreateContext();
        var message = CreateMessage(addresses);
        var result = await new IntakeStore(context).SubmitAsync(
            message,
            $"key-status-endpoint-{Guid.NewGuid():N}",
            KeyExpiresAt,
            CreatedAt);

        Assert.True(result.IsNew);
        Assert.Equal(message.Id, result.MessageId);
        return message;
    }

    private Message CreateMessage(string[] addresses)
    {
        var sender = SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim");
        var recipients = addresses
            .Select((address, index) => Recipient.Create(address, index, CreatedAt))
            .ToArray();

        return Message.Create(
            Scope,
            sender,
            "welcome",
            1,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["template"] = "welcome" },
            recipients,
            ExpiresAt,
            CreatedAt);
    }

    private async Task SetDispatchStateAsync(Guid messageId, Guid recipientId, OutboxState state)
    {
        await _fixture.ExecuteAsync(
            $"UPDATE mailer_outbox SET state = {(int)state} " +
            $"WHERE message_id = '{messageId}' AND recipient_id = '{recipientId}'");
    }

    private void AssertNoProviderIdentifiers(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    string lowered = property.Name.ToLowerInvariant();
                    foreach (string forbidden in ForbiddenKeyTokens)
                    {
                        Assert.False(
                            lowered.Contains(forbidden, StringComparison.Ordinal),
                            $"Forbidden provider/transport field name '{property.Name}' at {path} " +
                            $"(matched '{forbidden}').");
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

    /// <summary>
    /// Resolves a presented key to its stored credential by digest, exactly like the persistence
    /// lookup would. The raw key is never retained.
    /// </summary>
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

    /// <summary>
    /// Adapts the persistence primitive to the application-facing status contract. The persistence
    /// project does not reference the application project, so this thin adapter is the composition
    /// point that lets the endpoint test exercise the real contract against real reads.
    /// </summary>
    private sealed class StatusReaderAdapter : IMessageStatusReader
    {
        private readonly MessageStatusReader _reader;

        public StatusReaderAdapter(MessageStatusReader reader) => _reader = reader;

        public async Task<MessageStatus?> ReadAsync(
            MessageStatusQuery query,
            CancellationToken cancellationToken = default)
        {
            if (query is null)
            {
                throw new ArgumentNullException(nameof(query));
            }

            MessageStatusResult? result = await _reader
                .ReadAsync(query.MessageId, query.Tenant, query.App, cancellationToken)
                .ConfigureAwait(false);

            return result is null
                ? null
                : new MessageStatus(
                    result.MessageId,
                    result.Recipients.Select(ToStatus).ToList());
        }

        private static RecipientStatus ToStatus(MessageStatusRow row) => new()
        {
            MessageId = row.MessageId,
            RecipientId = row.RecipientId,
            Status = row.Status,
            LastAttemptId = row.LastAttemptId,
            UpdatedAt = row.UpdatedAt
        };
    }
}