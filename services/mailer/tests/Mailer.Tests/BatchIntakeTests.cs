using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused actual-host and PostgreSQL persistence tests for POST /v1/messages/batch.
/// Verifies per-item atomicity, invalid-item isolation (zero enqueue/quota), reordered
/// same-key retry idempotency, changed-content 409 per-item conflict, foreign scope
/// rejection, envelope bounds (100 items, 512 KiB raw UTF-8 including unknown/streaming
/// Content-Length, duplicate/missing keys), cancellation, uncertain commit/readback (503
/// retryable without definite rejection), and zero payload/secret logging.
/// </summary>
[Collection("IntakeMigration")]
public sealed class BatchIntakeTests : IAsyncLifetime
{
    private static readonly string RawApiKey = "mailer-batch-test-" + new string('a', 21);
    private static readonly string ForeignApiKey = "mailer-batch-foreign-" + new string('b', 21);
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

    private static readonly JsonSerializerOptions ApiJson = new(JsonSerializerDefaults.Web);

    private readonly IntakeMigrationFixture _fixture;
    private readonly FaultSwitch _faults = new();
    private readonly CapturingLoggerProvider _logs = new();

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    public BatchIntakeTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        if (await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'mailer_quota_reservations'") == 0)
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("004_quota.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE mailer_quota_reservations, mailer_quota_counters;");
        await _fixture.ResetAsync();

        _faults.Reset();
        _logs.Clear();
        _factory = CreateFactory();
        _client = _factory.CreateClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Batch_Commits_Valid_Items_Atomically_And_Isolates_Invalid_Sibling_Without_Quota_Or_Enqueue()
    {
        BatchMessageIntakeDto batch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-a", Message = ValidMessage("ada@invalid.test", "Ada") },
                new BatchMessageItemDto { ItemKey = "item-b", Message = ValidMessage("not-an-email", "Bad") },
                new BatchMessageItemDto { ItemKey = "item-c", Message = ValidMessage("grace@invalid.test", "Grace") }
            ]
        };

        using var response = await PostBatchAsync(batch);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        BatchMessageResultDto result = await ReadBodyAsync<BatchMessageResultDto>(response);
        BatchContractInvariants.ValidateResult(result);

        Assert.Equal(2, result.AcceptedCount);
        Assert.Equal(1, result.RejectedCount);
        Assert.Equal(3, result.Results.Count);

        BatchItemOutcomeDto outcomeA = result.Results[0];
        Assert.Equal("item-a", outcomeA.ItemKey);
        Assert.Equal(BatchItemStatus.Accepted, outcomeA.Status);
        Assert.NotNull(outcomeA.Accepted);
        Assert.Single(outcomeA.Accepted!.RecipientIds);

        BatchItemOutcomeDto outcomeB = result.Results[1];
        Assert.Equal("item-b", outcomeB.ItemKey);
        Assert.Equal(BatchItemStatus.Rejected, outcomeB.Status);
        Assert.Null(outcomeB.Accepted);
        Assert.NotEmpty(outcomeB.Errors!);
        Assert.Equal("invalid_recipient", outcomeB.Errors![0].Code);

        BatchItemOutcomeDto outcomeC = result.Results[2];
        Assert.Equal("item-c", outcomeC.ItemKey);
        Assert.Equal(BatchItemStatus.Accepted, outcomeC.Status);
        Assert.NotNull(outcomeC.Accepted);
        Assert.Single(outcomeC.Accepted!.RecipientIds);

        // Only A and C were persisted and charged quota; invalid B wrote nothing.
        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_recipients"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(2, await CountAsync("mailer_idempotency"));
        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        // Verify persisted message A is readable through GET /v1/messages/{id}.
        using var getRequest = new HttpRequestMessage(HttpMethod.Get, $"/v1/messages/{outcomeA.Accepted.MessageId}");
        getRequest.Headers.Add("X-Api-Key", RawApiKey);
        using var getResponse = await _client.SendAsync(getRequest);
        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
    }

    [Fact]
    public async Task Interruption_Leaves_C_Unprocessed_Reordered_Retry_Reuses_A_And_Finishes_C_And_Changed_A_Conflicts()
    {
        // Step 1: A commits, invalid B charges nothing, interruption aborts before C commits.
        _faults.ThrowCommitForKey = "item-c";
        BatchMessageIntakeDto initialBatch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-a", Message = ValidMessage("ada@invalid.test", "Ada") },
                new BatchMessageItemDto { ItemKey = "item-b", Message = ValidMessage("bad-recipient", "Bad") },
                new BatchMessageItemDto { ItemKey = "item-c", Message = ValidMessage("grace@invalid.test", "Grace") }
            ]
        };

        using var interruptedResponse = await PostBatchAsync(initialBatch);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, interruptedResponse.StatusCode);
        Assert.True(interruptedResponse.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(5));

        ProblemDto problem = await ReadBodyAsync<ProblemDto>(interruptedResponse);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", problem.Type);

        // A is already committed (1 message), B charged nothing, C is unprocessed and rolled back
        // atomically (neither message/outbox/idempotency nor quota reservation/counter for C).
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await CountAsync("mailer_recipients"));
        Assert.Equal(1, await CountAsync("mailer_outbox"));
        Assert.Equal(1, await CountAsync("mailer_idempotency"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(1, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        string persistedMessageIdA = (await _fixture.ScalarAsync<Guid>("SELECT id FROM mailer_messages LIMIT 1")).ToString("D");
        string persistedRecipientIdA = (await _fixture.ScalarAsync<Guid>("SELECT id FROM mailer_recipients LIMIT 1")).ToString("D");

        // Step 2: Reordered same-key retry [C, A] finishes C and yields original A IDs with 1 quota charge for A.
        _faults.ThrowCommitForKey = null;
        BatchMessageIntakeDto reorderedRetry = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-c", Message = ValidMessage("grace@invalid.test", "Grace") },
                new BatchMessageItemDto { ItemKey = "item-a", Message = ValidMessage("ada@invalid.test", "Ada") }
            ]
        };

        using var retryResponse = await PostBatchAsync(reorderedRetry);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);

        BatchMessageResultDto retryResult = await ReadBodyAsync<BatchMessageResultDto>(retryResponse);
        BatchContractInvariants.ValidateResult(retryResult);
        Assert.Equal(2, retryResult.AcceptedCount);
        Assert.Equal(0, retryResult.RejectedCount);

        BatchItemOutcomeDto retryC = retryResult.Results[0];
        BatchItemOutcomeDto retryA = retryResult.Results[1];
        Assert.Equal("item-c", retryC.ItemKey);
        Assert.Equal("item-a", retryA.ItemKey);
        Assert.Equal(persistedMessageIdA, retryA.Accepted!.MessageId);
        Assert.Equal([persistedRecipientIdA], retryA.Accepted.RecipientIds);

        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        // Step 3: Changed content for item-a yields typed idempotency_conflict without charging or creating a message.
        BatchMessageIntakeDto changedContent = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-a", Message = ValidMessage("ada@invalid.test", "ChangedName") }
            ]
        };

        using var conflictResponse = await PostBatchAsync(changedContent);
        Assert.Equal(HttpStatusCode.Accepted, conflictResponse.StatusCode);

        BatchMessageResultDto conflictResult = await ReadBodyAsync<BatchMessageResultDto>(conflictResponse);
        Assert.Equal(0, conflictResult.AcceptedCount);
        Assert.Equal(1, conflictResult.RejectedCount);
        Assert.Equal(BatchItemStatus.Rejected, conflictResult.Results[0].Status);
        Assert.Equal("idempotency_conflict", conflictResult.Results[0].Errors![0].Code);

        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Uncertain_Readback_Returns_503_And_Same_Key_Retry_Recovers_Original_Ids()
    {
        _faults.ReturnNullStatusForCount = 1;

        BatchMessageIntakeDto batch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-uncertain", Message = ValidMessage("ada@invalid.test", "Ada") }
            ]
        };

        using var uncertainResponse = await PostBatchAsync(batch);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, uncertainResponse.StatusCode);
        ProblemDto problem = await ReadBodyAsync<ProblemDto>(uncertainResponse);
        Assert.Equal("urn:mailer:problem:precommit-unavailable", problem.Type);

        // Retry with the same key succeeds without a second commit or second quota charge.
        using var retryResponse = await PostBatchAsync(batch);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);

        BatchMessageResultDto result = await ReadBodyAsync<BatchMessageResultDto>(retryResponse);
        Assert.Equal(1, result.AcceptedCount);
        Assert.Equal(1, await CountAsync("mailer_messages"));
        Assert.Equal(1, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Cancellation_Aborts_Before_Remaining_Items_And_Retry_Completes_Safely()
    {
        using var cts = new CancellationTokenSource();
        _faults.OnBeforeSubmit = key =>
        {
            if (key == "item-2")
            {
                cts.Cancel();
            }
        };

        BatchMessageIntakeDto batch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "item-1", Message = ValidMessage("ada@invalid.test", "Ada") },
                new BatchMessageItemDto { ItemKey = "item-2", Message = ValidMessage("bob@invalid.test", "Bob") }
            ]
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PostBatchAsync(batch, cancellationToken: cts.Token));
        Assert.Equal(1, await CountAsync("mailer_messages"));

        _faults.OnBeforeSubmit = null;
        using var retryResponse = await PostBatchAsync(batch);
        Assert.Equal(HttpStatusCode.Accepted, retryResponse.StatusCode);
        BatchMessageResultDto result = await ReadBodyAsync<BatchMessageResultDto>(retryResponse);
        Assert.Equal(2, result.AcceptedCount);
        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Foreign_Tenant_Sender_Is_Rejected_Per_Item_And_Missing_Key_Is_401()
    {
        BatchMessageIntakeDto batch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "foreign-item", Message = ValidMessage("ada@invalid.test", "Ada") }
            ]
        };

        // Foreign API key (globex) attempting to use acme's SeededSenderId is rejected per-item as forbidden_sender.
        using var foreignResponse = await PostBatchAsync(batch, apiKey: ForeignApiKey);
        Assert.Equal(HttpStatusCode.Accepted, foreignResponse.StatusCode);
        BatchMessageResultDto foreignResult = await ReadBodyAsync<BatchMessageResultDto>(foreignResponse);
        Assert.Equal(0, foreignResult.AcceptedCount);
        Assert.Equal(1, foreignResult.RejectedCount);
        Assert.Equal("forbidden_sender", foreignResult.Results[0].Errors![0].Code);
        Assert.Equal(0, await CountAsync("mailer_messages"));

        // Unauthenticated request without X-Api-Key fails closed with 401.
        using var unauthRequest = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/batch")
        {
            Content = new StringContent(JsonSerializer.Serialize(batch, ApiJson), Encoding.UTF8, "application/json")
        };
        using var unauthResponse = await _client.SendAsync(unauthRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);
    }

    [Fact]
    public async Task Envelope_Bounds_Reject_Empty_Over100_DuplicateKeys_Malformed_And_Oversized_Streaming_Body()
    {
        // Empty items
        using var emptyRes = await PostRawAsync("""{"items":[]}""");
        Assert.Equal(HttpStatusCode.BadRequest, emptyRes.StatusCode);

        // Over 100 items
        var over100 = new BatchMessageIntakeDto
        {
            Items = Enumerable.Range(1, 101)
                .Select(i => new BatchMessageItemDto { ItemKey = $"k-{i}", Message = ValidMessage("ada@invalid.test", "Ada") })
                .ToList()
        };
        using var over100Res = await PostBatchAsync(over100);
        Assert.Equal(HttpStatusCode.BadRequest, over100Res.StatusCode);

        // Duplicate item keys
        var dupKeys = new BatchMessageIntakeDto
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "dup", Message = ValidMessage("ada@invalid.test", "Ada") },
                new BatchMessageItemDto { ItemKey = "dup", Message = ValidMessage("bob@invalid.test", "Bob") }
            ]
        };
        using var dupRes = await PostBatchAsync(dupKeys);
        Assert.Equal(HttpStatusCode.BadRequest, dupRes.StatusCode);

        // Malformed JSON
        using var malformedRes = await PostRawAsync("{not-valid-json");
        Assert.Equal(HttpStatusCode.BadRequest, malformedRes.StatusCode);

        // Oversized streaming body (> 512 KiB) with unknown Content-Length (ContentLength == null)
        byte[] oversizedBytes = Encoding.UTF8.GetBytes("{\"items\":[{\"itemKey\":\"big\",\"message\":{\"note\":\"" + new string('x', BatchLimits.Default.MaxBatchBytes + 1024) + "\"}}]}");
        using var streamingContent = new UnknownLengthStreamContent(oversizedBytes);
        Assert.Null(streamingContent.Headers.ContentLength);

        using var streamReq = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/batch")
        {
            Content = streamingContent
        };
        streamReq.Headers.Add("X-Api-Key", RawApiKey);
        using var oversizedRes = await _client.SendAsync(streamReq);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedRes.StatusCode);

        Assert.Equal(0, await CountAsync("mailer_messages"));
    }

    [Fact]
    public async Task Batch_Processing_Never_Logs_Payloads_Recipients_Or_ApiKeys()
    {
        const string secretVar = "SensitivePayloadToken_98765";
        const string recipientEmail = "secret-recipient@invalid.test";

        BatchMessageIntakeDto batch = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "log-check-ok", Message = ValidMessage(recipientEmail, secretVar) },
                new BatchMessageItemDto { ItemKey = "log-check-bad", Message = ValidMessage("bad-addr", secretVar) }
            ]
        };

        using var response = await PostBatchAsync(batch);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        foreach (string entry in _logs.Messages)
        {
            Assert.DoesNotContain(RawApiKey, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(secretVar, entry, StringComparison.Ordinal);
            Assert.DoesNotContain(recipientEmail, entry, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Overlapping_Concurrent_Batches_Charge_Each_Item_Once_And_Isolate_Conflicts()
    {
        static MessageIntakeDto MultiRecipientMessage() => new()
        {
            SenderIdentityId = SeededSenderId,
            Recipients =
            [
                new MessageRecipientDto { Address = "ada@invalid.test" },
                new MessageRecipientDto { Address = "bob@invalid.test" }
            ],
            TemplateId = "welcome",
            TemplateVersion = 1,
            Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = "SharedMulti" }
        };

        BatchMessageIntakeDto batchA = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "shared-multi", Message = MultiRecipientMessage() },
                new BatchMessageItemDto { ItemKey = "shared-single", Message = ValidMessage("carol@invalid.test", "Carol") },
                new BatchMessageItemDto { ItemKey = "sibling-a", Message = ValidMessage("dave@invalid.test", "Dave") }
            ]
        };

        BatchMessageIntakeDto batchB = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "shared-single", Message = ValidMessage("carol@invalid.test", "Carol") },
                new BatchMessageItemDto { ItemKey = "sibling-b", Message = ValidMessage("eve@invalid.test", "Eve") },
                new BatchMessageItemDto { ItemKey = "shared-multi", Message = MultiRecipientMessage() }
            ]
        };

        BatchMessageIntakeDto batchC = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "shared-multi", Message = MultiRecipientMessage() },
                new BatchMessageItemDto { ItemKey = "sibling-c", Message = ValidMessage("frank@invalid.test", "Frank") }
            ]
        };

        HttpResponseMessage[] concurrentResponses = await Task.WhenAll(
            PostBatchAsync(batchA),
            PostBatchAsync(batchB),
            PostBatchAsync(batchC));

        BatchMessageResultDto[] results = new BatchMessageResultDto[concurrentResponses.Length];
        for (int i = 0; i < concurrentResponses.Length; i++)
        {
            using HttpResponseMessage response = concurrentResponses[i];
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            results[i] = await ReadBodyAsync<BatchMessageResultDto>(response);
            BatchContractInvariants.ValidateResult(results[i]);
            Assert.Equal(0, results[i].RejectedCount);
        }

        BatchItemOutcomeDto aMulti = results[0].Results.Single(r => r.ItemKey == "shared-multi");
        BatchItemOutcomeDto bMulti = results[1].Results.Single(r => r.ItemKey == "shared-multi");
        BatchItemOutcomeDto cMulti = results[2].Results.Single(r => r.ItemKey == "shared-multi");
        Assert.Equal(2, aMulti.Accepted!.RecipientIds.Count);
        Assert.Equal(aMulti.Accepted.MessageId, bMulti.Accepted!.MessageId);
        Assert.Equal(aMulti.Accepted.MessageId, cMulti.Accepted!.MessageId);
        Assert.Equal(aMulti.Accepted.RecipientIds, bMulti.Accepted.RecipientIds);
        Assert.Equal(aMulti.Accepted.RecipientIds, cMulti.Accepted.RecipientIds);

        BatchItemOutcomeDto aSingle = results[0].Results.Single(r => r.ItemKey == "shared-single");
        BatchItemOutcomeDto bSingle = results[1].Results.Single(r => r.ItemKey == "shared-single");
        Assert.Single(aSingle.Accepted!.RecipientIds);
        Assert.Equal(aSingle.Accepted.MessageId, bSingle.Accepted!.MessageId);
        Assert.Equal(aSingle.Accepted.RecipientIds, bSingle.Accepted.RecipientIds);

        // 5 distinct messages: shared-multi (2 recipients), shared-single (1), sibling-a (1), sibling-b (1), sibling-c (1) => 6 units.
        Assert.Equal(5, await CountAsync("mailer_messages"));
        Assert.Equal(6, await CountAsync("mailer_recipients"));
        Assert.Equal(6, await CountAsync("mailer_outbox"));
        Assert.Equal(5, await CountAsync("mailer_idempotency"));
        Assert.Equal(5, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(6, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));

        // Overlapping conflict + valid sibling batches: conflicting payload is rejected without extra charge while valid siblings commit independently.
        BatchMessageIntakeDto conflictBatch1 = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "shared-single", Message = ValidMessage("carol@invalid.test", "ChangedCarol1") },
                new BatchMessageItemDto { ItemKey = "sibling-d", Message = ValidMessage("grace@invalid.test", "Grace") }
            ]
        };

        BatchMessageIntakeDto conflictBatch2 = new()
        {
            Items =
            [
                new BatchMessageItemDto { ItemKey = "shared-multi", Message = MultiRecipientMessage() },
                new BatchMessageItemDto { ItemKey = "shared-single", Message = ValidMessage("carol@invalid.test", "ChangedCarol2") },
                new BatchMessageItemDto { ItemKey = "sibling-e", Message = ValidMessage("heidi@invalid.test", "Heidi") }
            ]
        };

        HttpResponseMessage[] conflictResponses = await Task.WhenAll(
            PostBatchAsync(conflictBatch1),
            PostBatchAsync(conflictBatch2));

        using (conflictResponses[0])
        using (conflictResponses[1])
        {
            Assert.Equal(HttpStatusCode.Accepted, conflictResponses[0].StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, conflictResponses[1].StatusCode);

            BatchMessageResultDto conflictResult1 = await ReadBodyAsync<BatchMessageResultDto>(conflictResponses[0]);
            BatchMessageResultDto conflictResult2 = await ReadBodyAsync<BatchMessageResultDto>(conflictResponses[1]);
            BatchContractInvariants.ValidateResult(conflictResult1);
            BatchContractInvariants.ValidateResult(conflictResult2);

            Assert.Equal(1, conflictResult1.AcceptedCount);
            Assert.Equal(1, conflictResult1.RejectedCount);
            Assert.Equal(BatchItemStatus.Rejected, conflictResult1.Results[0].Status);
            Assert.Equal("idempotency_conflict", conflictResult1.Results[0].Errors![0].Code);
            Assert.Equal(BatchItemStatus.Accepted, conflictResult1.Results[1].Status);

            Assert.Equal(2, conflictResult2.AcceptedCount);
            Assert.Equal(1, conflictResult2.RejectedCount);
            Assert.Equal(aMulti.Accepted.MessageId, conflictResult2.Results[0].Accepted!.MessageId);
            Assert.Equal(BatchItemStatus.Rejected, conflictResult2.Results[1].Status);
            Assert.Equal("idempotency_conflict", conflictResult2.Results[1].Errors![0].Code);
            Assert.Equal(BatchItemStatus.Accepted, conflictResult2.Results[2].Status);
        }

        // Only sibling-d and sibling-e were added (+2 messages, +2 recipients, +2 outbox rows, +2 quota units).
        Assert.Equal(7, await CountAsync("mailer_messages"));
        Assert.Equal(8, await CountAsync("mailer_recipients"));
        Assert.Equal(8, await CountAsync("mailer_outbox"));
        Assert.Equal(7, await CountAsync("mailer_idempotency"));
        Assert.Equal(7, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(8, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Staged_Intake_Does_Not_Hold_Quota_While_An_Independent_Key_Commits()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstStaged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _faults.AfterSubmitAsync = async (key, _, cancellationToken) =>
        {
            if (key == "staged-first")
            {
                firstStaged.TrySetResult();
                await releaseFirst.Task.WaitAsync(cancellationToken);
            }
        };

        Task<BatchMessageResultDto> first = PostSingleItemAsync("staged-first", deadline.Token);
        BatchMessageResultDto firstResult;
        try
        {
            await firstStaged.Task.WaitAsync(deadline.Token);
            var second = await PostSingleItemAsync("independent-second", deadline.Token);
            Assert.Equal(1, second.AcceptedCount);
            Assert.Equal(1, await CountAsync("mailer_messages"));
            Assert.Equal(1, await CountAsync("mailer_quota_reservations"));
        }
        finally
        {
            releaseFirst.TrySetResult();
            firstResult = await first;
        }

        Assert.Equal(1, firstResult.AcceptedCount);
        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Quota_Denial_Rolls_Back_All_Staged_Intake_Rows()
    {
        await _fixture.ExecuteAsync("""
            INSERT INTO mailer_quota_counters (tenant_id, app_id, stream_id, quota_limit, used_units, updated_at)
            VALUES ('acme', 'billing', 'transactional', 1000, 1000, now());
            """);
        bool staged = false;
        _faults.AfterSubmitAsync = (_, result, _) =>
        {
            staged = result.IsNew;
            return Task.CompletedTask;
        };

        var reply = await PostSingleItemAsync("over-quota");

        Assert.True(staged);
        Assert.Equal(0, reply.AcceptedCount);
        Assert.Equal("quota_exceeded", Assert.Single(Assert.Single(reply.Results).Errors!).Code);
        Assert.Equal(0, await CountAsync("mailer_messages"));
        Assert.Equal(0, await CountAsync("mailer_recipients"));
        Assert.Equal(0, await CountAsync("mailer_idempotency"));
        Assert.Equal(0, await CountAsync("mailer_outbox"));
        Assert.Equal(0, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(1000, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    [Fact]
    public async Task Reusing_An_Expired_Key_Charges_The_New_Message_Once()
    {
        var initial = await PostSingleItemAsync("renewed-key");
        var initialMessage = Assert.IsType<MessageAcceptedDto>(Assert.Single(initial.Results).Accepted);
        await _fixture.ExecuteAsync("""
            UPDATE mailer_idempotency
            SET created_at = now() - interval '2 days', expires_at = now() - interval '1 day'
            WHERE idempotency_key = 'renewed-key';
            """);

        var renewed = await PostSingleItemAsync("renewed-key");
        var renewedMessage = Assert.IsType<MessageAcceptedDto>(Assert.Single(renewed.Results).Accepted);
        var replay = await PostSingleItemAsync("renewed-key");
        var replayMessage = Assert.IsType<MessageAcceptedDto>(Assert.Single(replay.Results).Accepted);

        Assert.NotEqual(initialMessage.MessageId, renewedMessage.MessageId);
        Assert.Equal(renewedMessage.MessageId, replayMessage.MessageId);
        Assert.Equal(2, await CountAsync("mailer_messages"));
        Assert.Equal(2, await CountAsync("mailer_outbox"));
        Assert.Equal(2, await CountAsync("mailer_quota_reservations"));
        Assert.Equal(1, await CountAsync("mailer_quota_reservations WHERE reservation_key = 'intake:acme:billing:transactional:renewed-key'"));
        Assert.Equal(2, await _fixture.ScalarAsync<int>("SELECT used_units FROM mailer_quota_counters"));
    }

    private async Task<BatchMessageResultDto> PostSingleItemAsync(string key, CancellationToken cancellationToken = default)
    {
        using var response = await PostBatchAsync(new BatchMessageIntakeDto
        {
            Items = [new BatchMessageItemDto { ItemKey = key, Message = ValidMessage("fixture@invalid.test", "Fixture") }]
        }, cancellationToken: cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return await ReadBodyAsync<BatchMessageResultDto>(response);
    }

    private static MessageIntakeDto ValidMessage(string recipient, string name) => new()
    {
        SenderIdentityId = SeededSenderId,
        Recipients = [new MessageRecipientDto { Address = recipient }],
        TemplateId = "welcome",
        TemplateVersion = 1,
        Variables = new Dictionary<string, string>(StringComparer.Ordinal) { ["name"] = name }
    };

    private Task<HttpResponseMessage> PostBatchAsync(
        BatchMessageIntakeDto batch,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        PostRawAsync(JsonSerializer.Serialize(batch, ApiJson), apiKey, cancellationToken);

    private Task<HttpResponseMessage> PostRawAsync(
        string json,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/batch")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Api-Key", apiKey ?? RawApiKey);
        return _client.SendAsync(request, cancellationToken);
    }

    private async Task<long> CountAsync(string table) =>
        await _fixture.ScalarAsync<long>($"SELECT count(*) FROM {table}");

    private static async Task<T> ReadBodyAsync<T>(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, ApiJson)
            ?? throw new InvalidOperationException($"The response body was not valid {typeof(T).Name}: {json}");
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(_logs);
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IApiCredentialLookup>();
                services.AddSingleton<IApiCredentialLookup>(new FixedCredentialLookup(
                    ApiCredential.Create(CredentialId, Scope, RawApiKey),
                    ApiCredential.Create(ForeignCredentialId, ForeignScope, ForeignApiKey)));

                services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(_fixture.ConnectionString));

                services.AddScoped<IIntakeStore>(serviceProvider => new FaultingIntakeStore(
                    new IntakeStoreAdapter(new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())),
                    _faults));
                services.AddScoped<IIntakeQuota>(serviceProvider => new QuotaAdapter(
                    new QuotaReservationStore(serviceProvider.GetRequiredService<MailerDbContext>()),
                    1000));
                services.AddScoped<IIntakeTransaction>(serviceProvider => new IntakeTransactionAdapter(
                    new IntakeStore(serviceProvider.GetRequiredService<MailerDbContext>())));
                services.AddScoped<ITemplateVersionReader>(_ => new FakeTemplateReader(
                    PublishTemplate("welcome", 1, "Hello {{name}}"),
                    TemplateVariableSchema.Create(
                        [TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 4096)])));
                services.AddSingleton<ISenderIdentityLookup>(new FakeSenderLookup(
                    (SeededSenderId, SenderIdentity.Create(Scope, SenderVerificationStatus.Verified, "dkim")),
                    (ForeignSenderId, SenderIdentity.Create(ForeignScope, SenderVerificationStatus.Verified, "dkim"))));
                services.AddScoped<IMessageStatusReader>(serviceProvider => new FaultingStatusReader(
                    new StatusReaderAdapter(new MessageStatusReader(serviceProvider.GetRequiredService<MailerDbContext>())),
                    _faults));
            });
        });

    private static TemplateVersion PublishTemplate(string templateId, int version, string content)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow.AddMinutes(-10);
        TemplateDefinition definition = TemplateDefinition.Create(templateId, Scope, now);
        TemplateVersion draft = TemplateVersion.CreateDraft(definition, version, content, now.AddMinutes(-5));
        return TemplateVersion.Publish(draft, "admin", Scope, now.AddMinutes(-4));
    }

    private sealed class FaultSwitch
    {
        public string? ThrowCommitForKey { get; set; }
        public int ReturnNullStatusForCount { get; set; }
        public Action<string>? OnBeforeSubmit { get; set; }
        public Func<string, IntakeResult, CancellationToken, Task>? AfterSubmitAsync { get; set; }

        public void Reset()
        {
            ThrowCommitForKey = null;
            ReturnNullStatusForCount = 0;
            OnBeforeSubmit = null;
            AfterSubmitAsync = null;
        }
    }

    private sealed class FaultingIntakeStore : IIntakeStore
    {
        private readonly IIntakeStore _inner;
        private readonly FaultSwitch _faults;

        public FaultingIntakeStore(IIntakeStore inner, FaultSwitch faults)
        {
            _inner = inner;
            _faults = faults;
        }

        public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken cancellationToken = default)
        {
            _faults.OnBeforeSubmit?.Invoke(command.IdempotencyKey);
            cancellationToken.ThrowIfCancellationRequested();

            if (string.Equals(command.IdempotencyKey, _faults.ThrowCommitForKey, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Injected pre-commit failure.");
            }

            var result = await _inner.SubmitAsync(command, cancellationToken);
            if (_faults.AfterSubmitAsync is { } afterSubmit)
            {
                await afterSubmit(command.IdempotencyKey, result, cancellationToken);
            }
            return result;
        }
    }

    private sealed class FaultingStatusReader : IMessageStatusReader
    {
        private readonly IMessageStatusReader _inner;
        private readonly FaultSwitch _faults;

        public FaultingStatusReader(IMessageStatusReader inner, FaultSwitch faults)
        {
            _inner = inner;
            _faults = faults;
        }

        public Task<MessageStatus?> ReadAsync(MessageStatusQuery query, CancellationToken cancellationToken = default)
        {
            if (_faults.ReturnNullStatusForCount > 0)
            {
                _faults.ReturnNullStatusForCount--;
                return Task.FromResult<MessageStatus?>(null);
            }

            return _inner.ReadAsync(query, cancellationToken);
        }
    }

    private sealed class UnknownLengthStreamContent : HttpContent
    {
        private readonly byte[] _bytes;

        public UnknownLengthStreamContent(byte[] bytes)
        {
            _bytes = bytes;
            Headers.TryAddWithoutValidation("Content-Type", "application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(_bytes, 0, _bytes.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public void Clear() => Messages.Clear();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Messages);

        public void Dispose() { }

        private sealed class CapturingLogger : ILogger
        {
            private readonly ConcurrentQueue<string> _messages;

            public CapturingLogger(ConcurrentQueue<string> messages) => _messages = messages;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                _messages.Enqueue(formatter(state, exception));
        }
    }

    private sealed class FixedCredentialLookup : IApiCredentialLookup
    {
        private readonly Dictionary<string, ApiCredential> _credentials;

        public FixedCredentialLookup(params ApiCredential[] credentials) =>
            _credentials = credentials.ToDictionary(c => c.KeyHash, StringComparer.Ordinal);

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
        private readonly TemplateVersion _published;
        private readonly TemplateVariableSchema _schema;

        public FakeTemplateReader(TemplateVersion published, TemplateVariableSchema schema)
        {
            _published = published;
            _schema = schema;
        }

        public Task<TemplateVersion?> GetPublishedVersionAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<TemplateVersion?>(_published);

        public Task<TemplateVariableSchema?> GetSchemaAsync(
            string templateId,
            int templateVersion,
            CancellationToken cancellationToken = default) => Task.FromResult<TemplateVariableSchema?>(_schema);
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

    private sealed record ProblemDto(
        string Type,
        string Title,
        int Status,
        string Detail,
        string Instance,
        DateTimeOffset Timestamp);
}
