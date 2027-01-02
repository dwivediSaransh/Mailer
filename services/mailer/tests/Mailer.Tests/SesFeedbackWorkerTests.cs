using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon.SQS;
using Amazon.SQS.Model;
using Mailer.Contracts;
using Mailer.Feedback.Worker;
using Mailer.Infrastructure;
using Mailer.Persistence.PostgreSql;
using Mailer.Transport.Ses;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Mailer.Tests;

/// <summary>
/// Focused tests for MLR-0267: validates ECS configuration binding, PostgreSQL TLS enforcement,
/// exclusive SNS queue policy verification, disabled live provider route at release,
/// cancellation, failure after receive, DB commit before SQS acknowledgement, retried
/// acknowledgement, Send-after-handoff ignore, and replay after restart without AWS calls.
/// </summary>
public sealed class SesFeedbackWorkerTests : IClassFixture<IntakeMigrationFixture>, IAsyncLifetime
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private const string Region = "ap-south-1";
    private const string AccountId = "123456789012";
    private const string QueueName = "visionscan-ses-feedback";
    private const string QueueUrl = $"https://sqs.{Region}.amazonaws.com/{AccountId}/{QueueName}";
    private const string QueueArn = $"arn:aws:sqs:{Region}:{AccountId}:{QueueName}";
    private const string TopicArn = $"arn:aws:sns:{Region}:{AccountId}:visionscan-ses-events";
    private const string ConfigSet = "visionscan-transactional";
    private const string TenantId = "acme";
    private const string AppId = "billing";
    private const string StreamId = "transactional";
    private const string RouteVersionId = "route-ses-feedback-v1";
    private const string HandoffNamespace = "mailer:handoff:ses";
    private const string CallbackNamespace = "mailer:callback:ses";

    private readonly IntakeMigrationFixture _fixture;

    public SesFeedbackWorkerTests(IntakeMigrationFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();

        if (!await TableExistsAsync("mailer_attempt_leases"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("005_attempt_lease.sql"));
        }

        if (!await TableExistsAsync("mailer_delivery_events"))
        {
            await _fixture.ExecuteAsync(_fixture.ReadMigration("007_events.sql"));
        }

        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_delivery_events;");
        await _fixture.ExecuteAsync("TRUNCATE TABLE mailer_attempt_leases;");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void Parse_Rejects_Invalid_Or_Unpinned_Configuration_Before_Clients()
    {
        Dictionary<string, string?> missingQueue = CreateSettings();
        missingQueue.Remove("Mailer:Feedback:QueueUrl");
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(missingQueue));

        Dictionary<string, string?> mismatchedRegion = CreateSettings();
        mismatchedRegion["Mailer:Feedback:Region"] = "us-east-1";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(mismatchedRegion));

        Dictionary<string, string?> mismatchedTopicAccount = CreateSettings();
        mismatchedTopicAccount["Mailer:Feedback:TopicArn"] = $"arn:aws:sns:{Region}:999999999999:other-topic";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(mismatchedTopicAccount));

        Dictionary<string, string?> sameNamespaces = CreateSettings();
        sameNamespaces["Mailer:Feedback:CallbackNamespace"] = HandoffNamespace;
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(sameNamespaces));

        Dictionary<string, string?> nonTlsRemote = CreateSettings(runtimeMode: "Remote");
        nonTlsRemote["Mailer:Feedback:ConnectionString"] = "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Disable";
        Assert.Throws<InvalidOperationException>(() => SesFeedbackWorkerOptions.Parse(nonTlsRemote));

        Dictionary<string, string?> tlsRemote = CreateSettings(runtimeMode: "Remote");
        tlsRemote["Mailer:Feedback:ConnectionString"] = "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require";
        SesFeedbackWorkerOptions parsedRemote = SesFeedbackWorkerOptions.Parse(tlsRemote);
        Assert.Equal(RuntimeMode.Remote, parsedRemote.RuntimeMode);
        Assert.False(parsedRemote.LiveProviderRouteEnabled);
    }

    [Fact]
    public void Parse_Keeps_Live_Provider_Route_Disabled_At_Release()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());

        Assert.False(options.LiveProviderRouteEnabled);
        Assert.Equal(QueueArn, options.ExpectedQueueArn);
        Assert.Equal(AccountId, options.AccountId);
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefaultSqsClient(options));

        SesFeedbackWorkerOptions remoteDisabled = SesFeedbackWorkerOptions.Parse(
            CreateSettings(
                runtimeMode: "Remote",
                connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require"));
        Assert.False(remoteDisabled.LiveProviderRouteEnabled);
        Assert.Throws<InvalidOperationException>(() => AwsSesFeedbackQueue.CreateDefaultSqsClient(remoteDisabled));
    }

    [Fact]
    public async Task VerifyExclusiveSnsPolicy_Accepts_Pinned_Topic_And_Rejects_Wildcard_Or_Foreign_Policy()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());

        var validSqs = new FakeAmazonSqs(
            QueueArn,
            CreateExclusiveSnsPolicyJson(QueueArn, TopicArn, AccountId));
        var validQueue = new AwsSesFeedbackQueue(validSqs, options);
        await validQueue.VerifyExclusiveSnsPolicyAsync(CancellationToken.None);

        var wrongQueueArnSqs = new FakeAmazonSqs(
            $"arn:aws:sqs:{Region}:{AccountId}:other-queue",
            CreateExclusiveSnsPolicyJson(QueueArn, TopicArn, AccountId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(wrongQueueArnSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));

        var foreignTopicSqs = new FakeAmazonSqs(
            QueueArn,
            CreateExclusiveSnsPolicyJson(QueueArn, $"arn:aws:sns:{Region}:{AccountId}:wrong-topic", AccountId));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(foreignTopicSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));

        string wildcardPolicy = """
            {
              "Version": "2012-10-17",
              "Statement": [
                {
                  "Effect": "Allow",
                  "Principal": "*",
                  "Action": "sqs:SendMessage",
                  "Resource": "*"
                }
              ]
            }
            """;
        var wildcardSqs = new FakeAmazonSqs(QueueArn, wildcardPolicy);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new AwsSesFeedbackQueue(wildcardSqs, options).VerifyExclusiveSnsPolicyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RunAsync_Exits_Cleanly_On_Cancellation_Without_Acknowledging()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        using var cts = new CancellationTokenSource();

        var queue = new InMemoryFeedbackQueue();
        queue.OnReceive = _ =>
        {
            cts.Cancel();
            return [];
        };

        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        await worker.RunAsync(cts.Token);

        Assert.True(queue.PolicyVerified);
        Assert.Empty(queue.AcknowledgedHandles);
    }

    [Fact]
    public async Task ProcessMessage_Leaves_Malformed_WrongTopic_And_Unmatched_Events_Unacknowledged()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        SesFeedbackMessageOutcome malformed = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-1", "rh-1", "{not-json", 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged, malformed);

        string wrongTopicPayload = CreateSnsEnvelope(
            "sns-wrong-topic",
            $"arn:aws:sns:{Region}:{AccountId}:other-topic",
            CreateSesEventJson("Delivery", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), RouteVersionId, TenantId, ConfigSet));
        SesFeedbackMessageOutcome wrongTopic = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-2", "rh-2", wrongTopicPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.RejectedUnacknowledged, wrongTopic);

        string unmatchedPayload = CreateSnsEnvelope(
            "sns-unmatched",
            TopicArn,
            CreateSesEventJson("Delivery", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), RouteVersionId, TenantId, ConfigSet));
        SesFeedbackMessageOutcome unmatched = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-3", "rh-3", unmatchedPayload, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged, unmatched);

        Assert.Empty(queue.AcknowledgedHandles);
        Assert.Equal(0, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Acknowledges_Authenticated_Send_Only_After_Authoritative_Handoff()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        var queue = new InMemoryFeedbackQueue();
        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime)),
            new FixedClock(BaseTime.AddSeconds(5)));

        Guid unseededMsg = Guid.NewGuid();
        Guid unseededRcp = Guid.NewGuid();
        Guid unseededAttempt = Guid.NewGuid();
        string sendWithoutHandoff = CreateSnsEnvelope(
            "sns-send-no-handoff",
            TopicArn,
            CreateSesEventJson("Send", unseededMsg, unseededRcp, unseededAttempt, RouteVersionId, TenantId, ConfigSet));

        SesFeedbackMessageOutcome beforeHandoff = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-send-1", "rh-send-1", sendWithoutHandoff, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.UnmatchedUnacknowledged, beforeHandoff);
        Assert.Empty(queue.AcknowledgedHandles);

        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);
        string sendWithHandoff = CreateSnsEnvelope(
            "sns-send-with-handoff",
            TopicArn,
            CreateSesEventJson("Send", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        SesFeedbackMessageOutcome afterHandoff = await worker.ProcessMessageAsync(
            new SesFeedbackQueueMessage("sqs-send-2", "rh-send-2", sendWithHandoff, 1),
            CancellationToken.None);
        Assert.Equal(SesFeedbackMessageOutcome.SendIgnoredAcknowledged, afterHandoff);
        Assert.Equal(["rh-send-2"], queue.AcknowledgedHandles);
        Assert.Equal(1, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Commits_Database_Before_Acknowledgement_And_Handles_Failure_After_Receive()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);

        long callbackRowsAtAckTime = -1;
        var queue = new InMemoryFeedbackQueue();
        queue.OnAcknowledge = async _ =>
        {
            callbackRowsAtAckTime = await _fixture.ScalarAsync<long>(
                "SELECT count(*) FROM mailer_delivery_events WHERE provenance_class = 1;");
        };

        string validPayload = CreateSnsEnvelope(
            "sns-delivery-001",
            TopicArn,
            CreateSesEventJson("Delivery", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        queue.Enqueue(new SesFeedbackQueueMessage("sqs-del-1", "rh-del-1", validPayload, 1));
        queue.Enqueue(new SesFeedbackQueueMessage("sqs-bad-2", "rh-bad-2", "{corrupt-after-receive", 1));

        var worker = new SesFeedbackWorker(
            options,
            queue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(10))),
            new FixedClock(BaseTime.AddSeconds(10)));

        IReadOnlyList<SesFeedbackMessageOutcome> outcomes = await worker.PollAndProcessBatchAsync(CancellationToken.None);

        Assert.Equal(
            [SesFeedbackMessageOutcome.RecordedAcknowledged, SesFeedbackMessageOutcome.RejectedUnacknowledged],
            outcomes);
        Assert.Equal(1, callbackRowsAtAckTime);
        Assert.Equal(["rh-del-1"], queue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task ProcessMessage_Retries_Acknowledgement_And_Replay_After_Restart_Is_Idempotent()
    {
        SesFeedbackWorkerOptions options = SesFeedbackWorkerOptions.Parse(CreateSettings());
        SeededAttempt seeded = await SeedAuthoritativeHandoffAsync(options);

        string payload = CreateSnsEnvelope(
            "sns-delivery-retry-001",
            TopicArn,
            CreateSesEventJson("Delivery", seeded.MessageId, seeded.RecipientId, seeded.AttemptId, RouteVersionId, TenantId, ConfigSet));

        var firstQueue = new InMemoryFeedbackQueue { FailAckAttemptsRemaining = 1 };
        firstQueue.Enqueue(new SesFeedbackQueueMessage("sqs-retry-1", "rh-retry-1", payload, 1));

        var firstWorker = new SesFeedbackWorker(
            options,
            firstQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddSeconds(15))),
            new FixedClock(BaseTime.AddSeconds(15)));

        IReadOnlyList<SesFeedbackMessageOutcome> firstRun = await firstWorker.PollAndProcessBatchAsync(CancellationToken.None);
        Assert.Equal([SesFeedbackMessageOutcome.RecordedAcknowledged], firstRun);
        Assert.Equal(2, firstQueue.AckAttempts);
        Assert.Equal(["rh-retry-1"], firstQueue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());

        // Simulate worker restart with fresh queue and persistence factory against the same PostgreSQL database.
        var restartedQueue = new InMemoryFeedbackQueue();
        restartedQueue.Enqueue(new SesFeedbackQueueMessage("sqs-retry-1-redelivered", "rh-retry-2", payload, 2));

        var restartedWorker = new SesFeedbackWorker(
            options,
            restartedQueue,
            () => PostgresSesFeedbackPersistence.Create(options, new FixedClock(BaseTime.AddMinutes(1))),
            new FixedClock(BaseTime.AddMinutes(1)));

        IReadOnlyList<SesFeedbackMessageOutcome> replayRun = await restartedWorker.PollAndProcessBatchAsync(CancellationToken.None);
        Assert.Equal([SesFeedbackMessageOutcome.DuplicateAcknowledged], replayRun);
        Assert.Equal(["rh-retry-2"], restartedQueue.AcknowledgedHandles);
        Assert.Equal(2, await CountDeliveryEventsAsync());
    }

    [Fact]
    public async Task WorkerHost_DisabledStartup_Halts_Safely_Without_Aws_Or_Database_Client()
    {
        // The test host can resolve dependencies from ASP.NET Core. Launch the worker
        // from its own build output so the process uses the worker's dependency graph.
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        string configuration = testOutput.Parent!.Name;
        string workerDllPath = Path.Combine(
            FindMailerServiceRoot(), "src", "Mailer.Feedback.Worker", "bin",
            configuration, testOutput.Name, "Mailer.Feedback.Worker.dll");
        Assert.True(File.Exists(workerDllPath), $"Expected built worker at '{workerDllPath}'.");

        string tempWorkDir = Path.Combine(Path.GetTempPath(), $"mailer-disabled-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkDir);
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                WorkingDirectory = tempWorkDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(workerDllPath);

            foreach (KeyValuePair<string, string?> setting in CreateSettings(
                runtimeMode: "Local",
                connectionString: "Host=127.0.0.1;Port=1;Database=mailer_disabled_startup;Username=mailer;Password=not-used;SslMode=Disable"))
            {
                if (setting.Value is not null)
                {
                    startInfo.Environment[setting.Key.Replace(":", "__", StringComparison.Ordinal)] = setting.Value;
                }
            }
            startInfo.Environment["Mailer__Feedback__LiveProviderRouteEnabled"] = "false";

            using Process? process = Process.Start(startInfo);
            Assert.NotNull(process);

            Task<string> stdoutTask = process!.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeoutCts.Token);

            string stdout = (await stdoutTask).Trim();
            string stderr = (await stderrTask).Trim();

            Assert.True(process.ExitCode == 0, $"Disabled worker exited with {process.ExitCode}: {stderr}");
            Assert.Equal(string.Empty, stderr);
            Assert.Contains("live provider route is disabled at release. Halting safely before creating AWS clients.", stdout, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempWorkDir))
            {
                Directory.Delete(tempWorkDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task PublishFeedbackWorkerScript_Produces_FrameworkDependent_WinX64_Artifact_Digest_And_DisabledStartup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string serviceRoot = FindMailerServiceRoot();
        string disposableOutput = Path.Combine(Path.GetTempPath(), $"mailer-publish-rehearsal-{Guid.NewGuid():N}");
        try
        {
            var startInfo = CreatePublisherStartInfo(serviceRoot);
            startInfo.ArgumentList.Add("-OutputPath");
            startInfo.ArgumentList.Add(disposableOutput);
            startInfo.Environment.Remove("MSBUILDDISABLENODEREUSE");
            var (exitCode, stdout, stderr) = await RunPublisherProbeAsync(startInfo, TimeSpan.FromMinutes(2));
            Assert.True(exitCode == 0, $"publish-feedback-worker.ps1 exited with {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");

            string exePath = Path.Combine(disposableOutput, "Mailer.Feedback.Worker.exe");
            string dllPath = Path.Combine(disposableOutput, "Mailer.Feedback.Worker.dll");
            string runtimeConfigPath = Path.Combine(disposableOutput, "Mailer.Feedback.Worker.runtimeconfig.json");
            string manifestPath = Path.Combine(disposableOutput, "publish-manifest.json");

            Assert.True(File.Exists(exePath));
            Assert.True(File.Exists(dllPath));
            Assert.True(File.Exists(runtimeConfigPath));
            Assert.True(File.Exists(manifestPath));
            Assert.False(File.Exists(Path.Combine(disposableOutput, "coreclr.dll")));

            using JsonDocument runtimeConfig = JsonDocument.Parse(await File.ReadAllTextAsync(runtimeConfigPath));
            JsonElement runtimeOptions = runtimeConfig.RootElement.GetProperty("runtimeOptions");
            Assert.Equal("net11.0", runtimeOptions.GetProperty("tfm").GetString());
            Assert.Equal("Microsoft.NETCore.App", runtimeOptions.GetProperty("framework").GetProperty("name").GetString());
            Assert.StartsWith("11.", runtimeOptions.GetProperty("framework").GetProperty("version").GetString(), StringComparison.Ordinal);

            using JsonDocument manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            JsonElement root = manifest.RootElement;
            Assert.Equal("MLR-0272", root.GetProperty("story").GetString());
            Assert.Equal("net11.0", root.GetProperty("framework").GetString());
            Assert.Equal("win-x64", root.GetProperty("runtimeIdentifier").GetString());
            Assert.Equal("framework-dependent", root.GetProperty("deploymentMode").GetString());
            Assert.False(root.GetProperty("selfContained").GetBoolean());
            var git = new ProcessStartInfo
            {
                FileName = "git.exe",
                WorkingDirectory = serviceRoot,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "--no-replace-objects", "rev-parse", "HEAD", "HEAD^{tree}" })
                git.ArgumentList.Add(argument);
            var observedGit = await RunPublisherProbeAsync(git, TimeSpan.FromSeconds(15));
            Assert.True(observedGit.ExitCode == 0, observedGit.Stderr);
            var ids = observedGit.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, ids.Length);
            var source = root.GetProperty("source");
            Assert.Equal("local-rehearsal", source.GetProperty("observation").GetString());
            Assert.True(source.GetProperty("available").GetBoolean());
            Assert.Equal(ids[0], source.GetProperty("commit").GetString());
            Assert.Equal(ids[1], source.GetProperty("tree").GetString());
            Assert.Equal("services/mailer/src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj",
                source.GetProperty("projectRelativePath").GetString());

            JsonElement prereq = root.GetProperty("runtimePrerequisite");
            Assert.Equal("net11.0", prereq.GetProperty("tfm").GetString());
            Assert.Equal("Microsoft.NETCore.App", prereq.GetProperty("frameworkName").GetString());
            Assert.StartsWith("11.", prereq.GetProperty("frameworkVersion").GetString(), StringComparison.Ordinal);

            JsonElement artifacts = root.GetProperty("artifacts");
            Assert.Equal(ComputeSha256Hex(exePath), artifacts.GetProperty("exeSha256").GetString());
            Assert.Equal(ComputeSha256Hex(dllPath), artifacts.GetProperty("dllSha256").GetString());
            Assert.Equal(ComputeSha256Hex(runtimeConfigPath), artifacts.GetProperty("runtimeConfigSha256").GetString());

            Assert.Equal(1, root.GetProperty("artifactInventoryVersion").GetInt32());
            var inventory = root.GetProperty("artifactInventory");
            Assert.Equal(Directory.GetFiles(disposableOutput, "*", SearchOption.AllDirectories).Length - 1,
                inventory.GetArrayLength());
            const string dependencyName = "Mailer.Feedback.Worker.deps.json";
            string dependencyPath = Path.Combine(disposableOutput, dependencyName);
            Assert.Contains(inventory.EnumerateArray(), entry =>
                entry.GetProperty("path").GetString() == dependencyName &&
                entry.GetProperty("sha256").GetString() == ComputeSha256Hex(dependencyPath));

            JsonElement startupCheck = root.GetProperty("disabledStartupCheck");
            Assert.True(startupCheck.GetProperty("executed").GetBoolean());
            Assert.Equal(0, startupCheck.GetProperty("exitCode").GetInt32());
            Assert.False(startupCheck.GetProperty("liveProviderRouteEnabled").GetBoolean());
            Assert.False(startupCheck.GetProperty("windowsServiceRegistered").GetBoolean());

            Task<(int ExitCode, string Stdout, string Stderr)> VerifyAsync()
            {
                var verification = CreatePublisherStartInfo(serviceRoot);
                verification.ArgumentList.Add("-Verify");
                verification.ArgumentList.Add("-OutputPath");
                verification.ArgumentList.Add(disposableOutput);
                return RunPublisherProbeAsync(verification, TimeSpan.FromSeconds(30));
            }

            byte[] originalReceipt = await File.ReadAllBytesAsync(manifestPath);
            var intact = await VerifyAsync();
            Assert.True(intact.ExitCode == 0, intact.Stdout + "\n" + intact.Stderr);
            Assert.Contains("against the supplied receipt", intact.Stdout);
            Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(manifestPath));

            byte[] dependency = await File.ReadAllBytesAsync(dependencyPath);
            await File.AppendAllTextAsync(dependencyPath, "\n ");
            var tampered = await VerifyAsync();
            Assert.NotEqual(0, tampered.ExitCode);
            Assert.Contains("Publish inventory differs", tampered.Stderr);
            File.Delete(dependencyPath);
            var missing = await VerifyAsync();
            Assert.NotEqual(0, missing.ExitCode);
            Assert.Contains("Publish inventory count changed", missing.Stderr);
            await File.WriteAllBytesAsync(dependencyPath, dependency);
            await File.WriteAllTextAsync(Path.Combine(disposableOutput, "unlisted-fixture.txt"), "fixture");
            var extra = await VerifyAsync();
            Assert.NotEqual(0, extra.ExitCode);
            Assert.Contains("Publish inventory count changed", extra.Stderr);
            Assert.Equal(originalReceipt, await File.ReadAllBytesAsync(manifestPath));
            await File.WriteAllTextAsync(manifestPath, """{"artifactInventoryVersion":99}""");
            var unsupported = await VerifyAsync();
            Assert.NotEqual(0, unsupported.ExitCode);
            Assert.Contains("unsupported or empty artifact inventory", unsupported.Stderr);
        }
        finally
        {
            if (Directory.Exists(disposableOutput))
            {
                Directory.Delete(disposableOutput, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishFeedbackWorkerScript_RefusesAnExistingOutputOrReceipt(bool existingOutput)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var scratch = Path.Combine(tempRoot, $"mailer-publish-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        try
        {
            var output = Path.Combine(scratch, "output");
            var receipt = Path.Combine(scratch, "previous-publish.json");
            if (existingOutput)
                Directory.CreateDirectory(output);
            var sentinel = existingOutput ? Path.Combine(output, "previous-artifact.txt") : receipt;
            await File.WriteAllTextAsync(sentinel, "keep this existing fixture");

            var startInfo = CreatePublisherStartInfo(FindMailerServiceRoot());
            startInfo.ArgumentList.Add("-OutputPath");
            startInfo.ArgumentList.Add(output);
            startInfo.ArgumentList.Add("-ManifestPath");
            startInfo.ArgumentList.Add(receipt);
            startInfo.ArgumentList.Add("-SkipStartupCheck");
            startInfo.ArgumentList.Add("-CleanUp");
            var (exitCode, stdout, stderr) = await RunPublisherProbeAsync(startInfo, TimeSpan.FromMinutes(2));
            Assert.NotEqual(0, exitCode);
            Assert.Contains(existingOutput ? "Publish output already exists" : "Publish manifest destination is already in use",
                stderr);
            Assert.Equal("keep this existing fixture", await File.ReadAllTextAsync(sentinel));
            Assert.False(File.Exists(Path.Combine(output, "Mailer.Feedback.Worker.exe")));
            Assert.DoesNotContain("Published framework-dependent", stdout);
            Assert.Equal(existingOutput, Directory.Exists(output));
        }
        finally
        {
            if (Directory.Exists(scratch) && Path.GetDirectoryName(Path.GetFullPath(scratch)) == tempRoot)
                Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task PublishFeedbackWorkerScript_VerifyResolvesReceiptSpellingAndOnlyExcludesItsOwnMarker()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var scratch = Path.Combine(tempRoot, $"mailer-publish-inventory-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        try
        {
            const string payloadName = "plain.dll";
            var payload = Path.Combine(scratch, payloadName);
            var actualReceipt = Path.Combine(scratch, "MiXeD-Receipt.json");
            var owner = Guid.NewGuid().ToString("N");
            var markerName = $".mailer-publish-{owner}.owner";
            var markerPath = Path.Combine(scratch, markerName);
            await File.WriteAllTextAsync(payload, "fixture content");
            await File.WriteAllTextAsync(markerPath, owner);

            Task WriteReceiptAsync(string listedName) => File.WriteAllTextAsync(actualReceipt, JsonSerializer.Serialize(new
            {
                artifactInventoryVersion = 1,
                artifactCleanupMarker = markerName,
                artifactInventory = new[] { new
                {
                    path = listedName, bytes = new FileInfo(payload).Length, sha256 = ComputeSha256Hex(payload),
                } },
            }));

            Task<(int ExitCode, string Stdout, string Stderr)> VerifyAsync()
            {
                var startInfo = CreatePublisherStartInfo(FindMailerServiceRoot());
                startInfo.ArgumentList.Add("-Verify");
                startInfo.ArgumentList.Add("-OutputPath");
                startInfo.ArgumentList.Add(scratch);
                startInfo.ArgumentList.Add("-ManifestPath");
                startInfo.ArgumentList.Add(Path.Combine(scratch, "mixed-receipt.JSON"));
                return RunPublisherProbeAsync(startInfo, TimeSpan.FromSeconds(30));
            }

            await WriteReceiptAsync(payloadName);
            var intact = await VerifyAsync();
            Assert.True(intact.ExitCode == 0, intact.Stdout + "\n" + intact.Stderr);
            Assert.Equal(owner, await File.ReadAllTextAsync(markerPath));

            await WriteReceiptAsync("pl\u00adain.dll");
            var distinctName = await VerifyAsync();
            Assert.NotEqual(0, distinctName.ExitCode);
            Assert.Contains("Publish inventory differs", distinctName.Stderr);

            await WriteReceiptAsync(payloadName);
            await File.WriteAllTextAsync(markerPath, new string('0', 32));
            var wrongMarker = await VerifyAsync();
            Assert.NotEqual(0, wrongMarker.ExitCode);
            Assert.Contains("cleanup marker does not match", wrongMarker.Stderr);
        }
        finally
        {
            if (Directory.Exists(scratch) && Path.GetDirectoryName(Path.GetFullPath(scratch)) == tempRoot)
                Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task PublishFeedbackWorkerScript_CleanupPreservesAReplacementDirectory()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var serviceRoot = FindMailerServiceRoot();
        var scriptPath = Path.Combine(serviceRoot, "scripts", "publish-feedback-worker.ps1");
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var scratch = Path.Combine(tempRoot, $"mailer-publish-owner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        const string probe = """
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                $env:MAILER_PUBLISH_SCRIPT, [ref]$tokens, [ref]$errors)
            if ($errors.Count -ne 0) { throw 'Publisher script has parse errors.' }
            foreach ($name in @('Get-LocalPublishPath', 'New-OwnedPublishDirectory', 'Remove-OwnedPublishDirectory')) {
                $function = $ast.Find({
                    param($node)
                    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
                }, $true)
                . ([scriptblock]::Create($function.Extent.Text))
            }
            $root = Get-LocalPublishPath $env:MAILER_PUBLISH_OWNERSHIP_FIXTURE
            $output = Join-Path $root 'candidate'
            $moved = Join-Path $root 'original'
            $owner = New-OwnedPublishDirectory $output
            if ($owner.Path -ne $output) { throw 'Unexpected fixture path.' }
            [System.IO.Directory]::Move($output, $moved)
            $null = New-Item -ItemType Directory -Path $output
            $sentinel = Join-Path $output 'replacement.txt'
            [System.IO.File]::WriteAllText($sentinel, 'preserve the replacement')
            Remove-OwnedPublishDirectory $owner
            if ([System.IO.File]::ReadAllText($sentinel) -ne 'preserve the replacement') {
                throw 'Replacement destination was not preserved.'
            }
            $ownedOutput = Join-Path $root 'owned'
            $currentOwner = New-OwnedPublishDirectory $ownedOutput
            Remove-OwnedPublishDirectory $currentOwner
            if (Test-Path -LiteralPath $ownedOutput) { throw 'Owned output was not cleaned.' }
            """;
        try
        {
            var startInfo = CreatePowerShellStartInfo(serviceRoot);
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(probe)));
            startInfo.Environment["MAILER_PUBLISH_SCRIPT"] = scriptPath;
            startInfo.Environment["MAILER_PUBLISH_OWNERSHIP_FIXTURE"] = scratch;
            var (exitCode, stdout, stderr) = await RunPublisherProbeAsync(startInfo, TimeSpan.FromSeconds(20));
            Assert.True(exitCode == 0, stdout + "\n" + stderr);
            Assert.True(File.Exists(Path.Combine(scratch, "candidate", "replacement.txt")));
            Assert.False(Directory.Exists(Path.Combine(scratch, "owned")));
        }
        finally
        {
            if (Directory.Exists(scratch) && Path.GetDirectoryName(Path.GetFullPath(scratch)) == tempRoot)
                Directory.Delete(scratch, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishFeedbackWorkerScript_BoundsDisabledStartupAndDrainsBothStreams(bool hangs)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var serviceRoot = FindMailerServiceRoot();
        var pidFile = Path.Combine(Path.GetTempPath(), $"mailer-startup-probe-{Guid.NewGuid():N}.pid");
        const string probe = """
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                $env:MAILER_PUBLISH_SCRIPT, [ref]$tokens, [ref]$errors)
            if ($errors.Count -ne 0) { throw 'Publisher script has parse errors.' }
            $function = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq 'Invoke-DisabledStartupProcess'
            }, $true)
            . ([scriptblock]::Create($function.Extent.Text))
            $child = [System.Diagnostics.ProcessStartInfo]::new()
            $child.FileName = (Get-Process -Id $PID).Path
            $child.UseShellExecute = $false
            $child.CreateNoWindow = $true
            $child.RedirectStandardOutput = $true
            $child.RedirectStandardError = $true
            $payload = if ($env:MAILER_STARTUP_PROBE_MODE -eq 'hang') {
                '[IO.File]::WriteAllText($env:MAILER_STARTUP_PROBE_PID, [string]$PID); Start-Sleep -Seconds 60'
            } else {
                '[Console]::Error.Write("x" * 131072); [Console]::Out.Write("rehearsal fixture"); exit 7'
            }
            $encoded = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($payload))
            $child.Arguments = "-NoProfile -NonInteractive -EncodedCommand $encoded"
            if ($env:MAILER_STARTUP_PROBE_MODE -eq 'hang') {
                $timedOut = $false
                try {
                    $null = Invoke-DisabledStartupProcess -StartInfo $child -TimeoutMilliseconds 3000
                }
                catch {
                    if ($_.Exception.Message -notmatch 'timed out') { throw }
                    $timedOut = $true
                }
                $childPid = [int][IO.File]::ReadAllText($env:MAILER_STARTUP_PROBE_PID)
                if (-not $timedOut -or (Get-Process -Id $childPid -ErrorAction SilentlyContinue)) {
                    throw 'The hanging child was not stopped by the deadline.'
                }
                Write-Output 'Hanging startup child stopped'
            }
            else {
                $result = Invoke-DisabledStartupProcess -StartInfo $child -TimeoutMilliseconds 10000
                if ($result.ExitCode -ne 7 -or $result.Stdout -ne 'rehearsal fixture' -or
                    $result.Stderr.Length -ne 131072) { throw 'The process result or redirected streams changed.' }
                Write-Output 'Noisy startup streams drained'
            }
            """;
        try
        {
            var startInfo = CreatePowerShellStartInfo(serviceRoot);
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(probe)));
            startInfo.Environment["MAILER_PUBLISH_SCRIPT"] = Path.Combine(serviceRoot, "scripts", "publish-feedback-worker.ps1");
            startInfo.Environment["MAILER_STARTUP_PROBE_MODE"] = hangs ? "hang" : "noisy";
            startInfo.Environment["MAILER_STARTUP_PROBE_PID"] = pidFile;
            var (exitCode, stdout, stderr) = await RunPublisherProbeAsync(startInfo, TimeSpan.FromSeconds(20));
            Assert.True(exitCode == 0, stdout + "\n" + stderr);
            Assert.Contains(hangs ? "Hanging startup child stopped" : "Noisy startup streams drained", stdout);
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task PublishFeedbackWorkerScript_ObservesActualLocalGitWithoutLeakingOriginCredentials()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var serviceRoot = FindMailerServiceRoot();
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var scratch = Path.Combine(tempRoot, $"mailer-publish-source-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        const string probe = """
            $ErrorActionPreference = 'Stop'
            $tokens = $null
            $errors = $null
            $ast = [System.Management.Automation.Language.Parser]::ParseFile(
                $env:MAILER_PUBLISH_SCRIPT, [ref]$tokens, [ref]$errors)
            if ($errors.Count -ne 0) { throw 'Publisher script has parse errors.' }
            foreach ($name in @('Get-LocalPublishPath', 'Get-PublishPathSpelling', 'Get-ObservedGitOutput',
                               'Get-ObservedGitOrigin', 'Get-PublishSourceSnapshot', 'Confirm-PublishSource')) {
                $function = $ast.Find({
                    param($node)
                    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
                }, $true)
                . ([scriptblock]::Create($function.Extent.Text))
            }
            $repo = Join-Path $env:MAILER_PUBLISH_SOURCE_FIXTURE 'repo'
            $outside = Join-Path $env:MAILER_PUBLISH_SOURCE_FIXTURE 'outside'
            $null = New-Item -ItemType Directory -Path $repo
            $null = New-Item -ItemType Directory -Path $outside
            $project = Join-Path $repo 'fixture.csproj'
            $unknown = Join-Path $outside 'fixture.csproj'
            [IO.File]::WriteAllText($project, '<Project/>')
            [IO.File]::WriteAllText($unknown, '<Project/>')
            $git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
            function Invoke-FixtureGit {
                param([string[]]$Arguments)
                $command = Get-ObservedGitOutput $git $repo $Arguments
                if ($command.ExitCode -ne 0) { throw 'Disposable Git fixture failed.' }
            }
            Invoke-FixtureGit @('init', '--quiet', '-b', 'rehearsal-fixture')
            Invoke-FixtureGit @('remote', 'add', 'origin', 'https://fixture-user:fixture-value@example.invalid/group/repo.git?private=fixture-query')
            Invoke-FixtureGit @('add', 'fixture.csproj')
            Invoke-FixtureGit @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'fixture')
            $env:GIT_DIR = Join-Path $outside '.git'
            $before = Get-PublishSourceSnapshot $project
            if (-not $before.available -or -not $before.clean -or $before.branch -ne 'rehearsal-fixture' -or
                $before.origin -cne 'https://example.invalid/group/repo.git' -or $before.projectRelativePath -ne 'fixture.csproj') {
                throw 'Observed Git identity was unexpectedly missing, redirected or unsanitized.'
            }
            if ($env:GIT_DIR -ne (Join-Path $outside '.git')) { throw 'Git override was not restored.' }
            if ((Get-PublishSourceSnapshot $unknown).available) { throw 'An outside-Git project gained provenance.' }
            Remove-Item Env:GIT_DIR
            [IO.File]::AppendAllText($project, ' ')
            $dirty = Confirm-PublishSource $before (Get-PublishSourceSnapshot $project)
            if (-not $dirty.worktreeCleanBefore -or $dirty.worktreeCleanAfter -or $dirty.observation -ne 'local-rehearsal') {
                throw 'Modified worktree status was not reflected honestly.'
            }
            Invoke-FixtureGit @('add', 'fixture.csproj')
            Invoke-FixtureGit @('-c', 'user.name=Fixture', '-c', 'user.email=fixture@example.invalid', 'commit', '--quiet', '-m', 'changed')
            try {
                $null = Confirm-PublishSource $before (Get-PublishSourceSnapshot $project)
                throw 'Known source change was accepted.'
            }
            catch {
                if ($_.Exception.Message -notmatch '^Git source identity changed') { throw }
            }
            Write-Output 'Observed local Git source verified'
            """;
        try
        {
            var startInfo = CreatePowerShellStartInfo(serviceRoot);
            startInfo.ArgumentList.Add("-EncodedCommand");
            startInfo.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(probe)));
            startInfo.Environment["MAILER_PUBLISH_SCRIPT"] = Path.Combine(serviceRoot, "scripts", "publish-feedback-worker.ps1");
            startInfo.Environment["MAILER_PUBLISH_SOURCE_FIXTURE"] = scratch;
            foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS" })
                startInfo.Environment.Remove(key);
            var (exitCode, stdout, stderr) = await RunPublisherProbeAsync(startInfo, TimeSpan.FromSeconds(30));
            Assert.True(exitCode == 0, stdout + "\n" + stderr);
            Assert.Contains("Observed local Git source verified", stdout);
            Assert.DoesNotContain("fixture-value", stdout + stderr);
            Assert.DoesNotContain("fixture-query", stdout + stderr);
        }
        finally
        {
            if (Directory.Exists(scratch) && Path.GetDirectoryName(Path.GetFullPath(scratch)) == tempRoot)
            {
                var enumeration = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                };
                foreach (var file in Directory.EnumerateFiles(scratch, "*", enumeration))
                {
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(scratch, recursive: true);
            }
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPublisherProbeAsync(
        ProcessStartInfo startInfo, TimeSpan budget)
    {
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(budget);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token);
            return (process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static ProcessStartInfo CreatePublisherStartInfo(string serviceRoot)
    {
        var scriptPath = Path.Combine(serviceRoot, "scripts", "publish-feedback-worker.ps1");
        Assert.True(File.Exists(scriptPath), $"Expected publish script at '{scriptPath}'.");
        var startInfo = CreatePowerShellStartInfo(serviceRoot);
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        return startInfo;
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string serviceRoot)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = serviceRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass" })
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static string FindMailerServiceRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "Mailer.sln");
            if (File.Exists(candidate))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate services/mailer root containing Mailer.sln.");
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexStringLower(hash);
    }

    private Dictionary<string, string?> CreateSettings(
        string runtimeMode = "Local",
        string? connectionString = null) => new(StringComparer.Ordinal)
    {
        ["Mailer:Feedback:RuntimeMode"] = runtimeMode,
        ["Mailer:Feedback:Region"] = Region,
        ["Mailer:Feedback:QueueUrl"] = QueueUrl,
        ["Mailer:Feedback:TopicArn"] = TopicArn,
        ["Mailer:Feedback:ConfigurationSet"] = ConfigSet,
        ["Mailer:Feedback:TenantId"] = TenantId,
        ["Mailer:Feedback:AppId"] = AppId,
        ["Mailer:Feedback:StreamId"] = StreamId,
        ["Mailer:Feedback:RouteVersionId"] = RouteVersionId,
        ["Mailer:Feedback:HandoffNamespace"] = HandoffNamespace,
        ["Mailer:Feedback:CallbackNamespace"] = CallbackNamespace,
        ["Mailer:Feedback:ConnectionString"] = connectionString ?? _fixture.ConnectionString
    };

    private async Task<SeededAttempt> SeedAuthoritativeHandoffAsync(SesFeedbackWorkerOptions options)
    {
        var messageId = Guid.NewGuid();
        var recipientId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();

        await using (var connection = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO mailer_messages (
                    id, tenant_id, app_id, stream_id, template_id,
                    template_version, content_hash, variables, expires_at, created_at
                )
                VALUES (
                    @messageId, @tenantId, @appId, @streamId, 'welcome',
                    1, @contentHash, '{}', @expiresAt, @createdAt
                );

                INSERT INTO mailer_recipients (
                    id, message_id, sequence, address, created_at
                )
                VALUES (
                    @recipientId, @messageId, 0, 'recipient@example.invalid', @createdAt
                );

                INSERT INTO mailer_attempt_leases (
                    attempt_id, fence, lease_owner, claimed_at, lease_expires_at,
                    state, completed_at, terminal_outcome
                )
                VALUES (
                    @attemptId, 1, 'worker-fixture', @createdAt, @expiresAt,
                    1, @createdAt, 0
                );
                """, connection);

            cmd.Parameters.AddWithValue("messageId", messageId);
            cmd.Parameters.AddWithValue("tenantId", TenantId);
            cmd.Parameters.AddWithValue("appId", AppId);
            cmd.Parameters.AddWithValue("streamId", StreamId);
            cmd.Parameters.AddWithValue("contentHash", new string('a', 64));
            cmd.Parameters.AddWithValue("expiresAt", BaseTime.AddDays(1));
            cmd.Parameters.AddWithValue("recipientId", recipientId);
            cmd.Parameters.AddWithValue("attemptId", attemptId);
            cmd.Parameters.AddWithValue("createdAt", BaseTime);
            await cmd.ExecuteNonQueryAsync();
        }

        DbContextOptions<MailerDbContext> dbOptions = new DbContextOptionsBuilder<MailerDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;

        await using var dbContext = new MailerDbContext(dbOptions);
        var store = new CallbackCorrelationStore(
            dbContext,
            options.CreateRouteVersion(),
            HandoffNamespace,
            CallbackNamespace,
            new FixedClock(BaseTime));

        CallbackWriteStatus status = await store.RecordHandoffAsync(new DeliveryEvent
        {
            EventId = $"evt-handoff-{attemptId:N}",
            TenantId = TenantId,
            MessageId = messageId.ToString("D"),
            RecipientId = recipientId.ToString("D"),
            AttemptId = attemptId.ToString("D"),
            RouteVersionId = RouteVersionId,
            Type = DeliveryEventType.AcceptedByTransport,
            OccurredAt = BaseTime,
            ObservedAt = BaseTime,
            ProvenanceClass = DeliveryProvenanceClass.ServerObserved,
            SourceNamespace = HandoffNamespace,
            SourceEventId = $"handoff-{attemptId:N}",
            Quarantined = false
        });

        Assert.Equal(CallbackWriteStatus.Recorded, status);
        return new SeededAttempt(messageId, recipientId, attemptId);
    }

    private async Task<bool> TableExistsAsync(string tableName)
    {
        long count = await _fixture.ScalarAsync<long>(
            $"SELECT count(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = '{tableName}'");
        return count > 0;
    }

    private Task<long> CountDeliveryEventsAsync() =>
        _fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_delivery_events;");

    private static string CreateExclusiveSnsPolicyJson(string queueArn, string topicArn, string accountId) =>
        $$"""
        {
          "Version": "2012-10-17",
          "Statement": [
            {
              "Sid": "AllowExclusiveSnsTopic",
              "Effect": "Allow",
              "Principal": { "Service": "sns.amazonaws.com" },
              "Action": "sqs:SendMessage",
              "Resource": "{{queueArn}}",
              "Condition": {
                "ArnEquals": { "aws:SourceArn": "{{topicArn}}" },
                "StringEquals": { "aws:SourceAccount": "{{accountId}}" }
              }
            }
          ]
        }
        """;

    private static string CreateSnsEnvelope(string snsMessageId, string topicArn, string innerSesEventJson) =>
        JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = snsMessageId,
            TopicArn = topicArn,
            Timestamp = BaseTime.ToString("O"),
            Message = innerSesEventJson
        });

    private static string CreateSesEventJson(
        string eventType,
        Guid messageId,
        Guid recipientId,
        Guid attemptId,
        string routeVersionId,
        string tenantId,
        string configSet)
    {
        var tags = new Dictionary<string, string[]>
        {
            [SesSnsNotificationReader.ConfigurationSetTagKey] = [configSet],
            [SesEventNormalizer.TenantTagKey] = [tenantId],
            [SesEventNormalizer.MessageTagKey] = [messageId.ToString("D")],
            [SesEventNormalizer.RecipientTagKey] = [recipientId.ToString("D")],
            [SesEventNormalizer.AttemptTagKey] = [attemptId.ToString("D")],
            [SesEventNormalizer.RouteVersionTagKey] = [routeVersionId],
        };

        var payload = new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["mail"] = new
            {
                timestamp = BaseTime.ToString("O"),
                messageId = $"ses-msg-{attemptId:N}",
                destination = new[] { "recipient@example.invalid" },
                tags
            }
        };

        if (string.Equals(eventType, "Delivery", StringComparison.OrdinalIgnoreCase))
        {
            payload["delivery"] = new
            {
                timestamp = BaseTime.AddSeconds(5).ToString("O"),
                recipients = new[] { "recipient@example.invalid" }
            };
        }
        else if (string.Equals(eventType, "Send", StringComparison.OrdinalIgnoreCase))
        {
            payload["send"] = new { };
        }

        return JsonSerializer.Serialize(payload);
    }

    private sealed record SeededAttempt(Guid MessageId, Guid RecipientId, Guid AttemptId);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class InMemoryFeedbackQueue : ISesFeedbackQueue, IDisposable
    {
        private readonly Queue<SesFeedbackQueueMessage> _messages = new();
        public bool PolicyVerified { get; private set; }
        public bool Disposed { get; private set; }
        public int AckAttempts { get; private set; }
        public int FailAckAttemptsRemaining { get; set; }
        public List<string> AcknowledgedHandles { get; } = [];
        public Func<CancellationToken, IReadOnlyList<SesFeedbackQueueMessage>>? OnReceive { get; set; }
        public Func<string, Task>? OnAcknowledge { get; set; }

        public void Enqueue(SesFeedbackQueueMessage message) => _messages.Enqueue(message);

        public Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken)
        {
            PolicyVerified = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (OnReceive is not null)
            {
                return Task.FromResult(OnReceive(cancellationToken));
            }

            var batch = new List<SesFeedbackQueueMessage>();
            while (_messages.Count > 0)
            {
                batch.Add(_messages.Dequeue());
            }

            return Task.FromResult<IReadOnlyList<SesFeedbackQueueMessage>>(batch);
        }

        public async Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            AckAttempts++;
            if (FailAckAttemptsRemaining > 0)
            {
                FailAckAttemptsRemaining--;
                throw new InvalidOperationException("Simulated transient SQS delete failure.");
            }

            if (OnAcknowledge is not null)
            {
                await OnAcknowledge(receiptHandle).ConfigureAwait(false);
            }

            AcknowledgedHandles.Add(receiptHandle);
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeAmazonSqs(string queueArn, string policyJson) : AmazonSQSClient(
        new Amazon.Runtime.AnonymousAWSCredentials(),
        new AmazonSQSConfig { ServiceURL = "http://127.0.0.1:4566" })
    {
        public override Task<GetQueueAttributesResponse> GetQueueAttributesAsync(
            GetQueueAttributesRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new GetQueueAttributesResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                Attributes = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["QueueArn"] = queueArn,
                    ["Policy"] = policyJson
                }
            });
        }
    }
}

public sealed class SesFeedbackWorkerTests_Host
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private const string Region = "ap-south-1";
    private const string AccountId = "123456789012";
    private const string QueueUrl = $"https://sqs.{Region}.amazonaws.com/{AccountId}/visionscan-ses-feedback";
    private const string TopicArn = $"arn:aws:sns:{Region}:{AccountId}:visionscan-ses-events";
    private const string ConfigSet = "visionscan-transactional";
    private const string TenantId = "acme";
    private const string AppId = "billing";
    private const string StreamId = "transactional";
    private const string RouteVersionId = "route-ses-feedback-v1";
    private const string HandoffNamespace = "mailer:handoff:ses";
    private const string CallbackNamespace = "mailer:callback:ses";

    [Fact]
    public async Task FeedbackWorkerHost_WindowsService_DisabledStartup_Halts_Safely_Without_Creating_Queue_Or_Storage()
    {
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;
        var stdout = new List<string>();
        var stderr = new List<string>();

        Dictionary<string, string?> env = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        env["Mailer__Feedback__LiveProviderRouteEnabled"] = "false";

        int exitCode = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.WindowsServiceFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            stdout.Add,
            stderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: env);

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
        Assert.Contains(
            stdout,
            line => line.Contains("live provider route is disabled at release. Halting safely before creating AWS clients.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FeedbackWorkerHost_WindowsService_InvalidSettings_Or_UnsupportedPlatform_FailsClosed()
    {
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;

        Dictionary<string, string?> validEnv = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        validEnv["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var unsupportedStderr = new List<string>();
        int unsupportedExit = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.WindowsServiceFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            unsupportedStderr.Add,
            isWindowsPlatform: () => false,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: validEnv);

        Assert.Equal(2, unsupportedExit);
        Assert.Contains(unsupportedStderr, msg => msg.Contains("only supported on Windows", StringComparison.Ordinal));
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);

        Dictionary<string, string?> localEnabledEnv = CreateEnvironmentSettings(
            runtimeMode: "Local",
            connectionString: "Host=127.0.0.1;Database=mailer;Username=mailer;SslMode=Disable");
        localEnabledEnv["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var localStderr = new List<string>();
        int localExit = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.WindowsServiceFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            localStderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: localEnabledEnv);

        Assert.Equal(2, localExit);
        Assert.Contains(localStderr, msg => msg.Contains("requires RuntimeMode=Remote", StringComparison.Ordinal));
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);

        Dictionary<string, string?> invalidBoolEnv = CreateEnvironmentSettings(
            runtimeMode: "Local",
            connectionString: "Host=127.0.0.1;Database=mailer;Username=mailer;SslMode=Disable");
        invalidBoolEnv["Mailer__Feedback__WindowsService"] = "not-a-bool";

        var invalidBoolStderr = new List<string>();
        int invalidBoolExit = await FeedbackWorkerHost.RunAsync(
            [],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            invalidBoolStderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: invalidBoolEnv);

        Assert.Equal(2, invalidBoolExit);
        Assert.Contains(invalidBoolStderr, msg => msg.Contains("must be a boolean", StringComparison.Ordinal));
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
    }

    [Fact]
    public async Task FeedbackWorkerHost_WindowsService_Uses_Deterministic_Configuration_Root()
    {
        string configRoot = Path.Combine(Path.GetTempPath(), $"mailer-service-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(configRoot);
        try
        {
            string appSettingsJson = JsonSerializer.Serialize(new
            {
                Mailer = new
                {
                    Feedback = new
                    {
                        WindowsService = true,
                        RuntimeMode = "Local",
                        LiveProviderRouteEnabled = false,
                        Region = Region,
                        QueueUrl = QueueUrl,
                        TopicArn = TopicArn,
                        ConfigurationSet = ConfigSet,
                        TenantId = TenantId,
                        AppId = AppId,
                        StreamId = StreamId,
                        RouteVersionId = RouteVersionId,
                        HandoffNamespace = HandoffNamespace,
                        CallbackNamespace = CallbackNamespace,
                        ConnectionString = "Host=127.0.0.1;Database=mailer;Username=mailer;SslMode=Disable"
                    }
                }
            });
            await File.WriteAllTextAsync(Path.Combine(configRoot, "appsettings.json"), appSettingsJson);

            var stdout = new List<string>();
            var stderr = new List<string>();
            int exitCode = await FeedbackWorkerHost.RunAsync(
                [],
                _ => throw new InvalidOperationException("Queue must not be created when disabled."),
                _ => throw new InvalidOperationException("Persistence must not be created when disabled."),
                TimeProvider.System,
                stdout.Add,
                stderr.Add,
                isWindowsPlatform: () => true,
                isWindowsServiceProcess: () => false,
                contentRootPath: configRoot,
                environmentVariables: new Dictionary<string, string?>(StringComparer.Ordinal));

            Assert.Equal(0, exitCode);
            Assert.Empty(stderr);
            Assert.Contains(
                stdout,
                line => line.Contains("live provider route is disabled at release. Halting safely before creating AWS clients.", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(configRoot))
            {
                Directory.Delete(configRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task FeedbackWorkerHost_WindowsService_Propagates_Shutdown_Cancellation_Disposes_And_Never_Acknowledges_Uncommitted_Items()
    {
        using var shutdownCts = new CancellationTokenSource();
        var callbackCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new FakeHostQueue();
        Guid messageId = Guid.NewGuid();
        Guid recipientId = Guid.NewGuid();
        Guid attemptId = Guid.NewGuid();
        var persistence = new FakeHostPersistence
        {
            OnResolveReceipt = candidate => candidate == attemptId ? (messageId, recipientId) : null,
            OnRecordCallback = async (_, ct) =>
            {
                shutdownCts.Cancel();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).WaitAsync(TimeSpan.FromSeconds(5));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    callbackCancelled.SetResult();
                    throw;
                }

                throw new InvalidOperationException("The uncommitted fixture callback must be cancelled.");
            }
        };

        string innerJson = JsonSerializer.Serialize(new
        {
            eventType = "Delivery",
            mail = new
            {
                timestamp = BaseTime.ToString("O"),
                messageId = $"ses-msg-{attemptId:N}",
                destination = new[] { "recipient@example.invalid" },
                tags = new Dictionary<string, string[]>
                {
                    [SesSnsNotificationReader.ConfigurationSetTagKey] = [ConfigSet],
                    [SesRequestMapper.AttemptTagKey] = [attemptId.ToString("D")],
                }
            },
            delivery = new
            {
                timestamp = BaseTime.AddSeconds(5).ToString("O"),
                recipients = new[] { "recipient@example.invalid" }
            }
        });
        string envelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-host-cancel-1",
            TopicArn = TopicArn,
            Timestamp = BaseTime.ToString("O"),
            Message = innerJson
        });
        queue.Enqueue(new SesFeedbackQueueMessage("msg-host-cancel-1", "rh-host-cancel-1", envelope, 1));

        Dictionary<string, string?> env = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        env["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var stdout = new List<string>();
        var stderr = new List<string>();

        int exitCode = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.WindowsServiceFlag],
            _ => queue,
            _ => persistence,
            TimeProvider.System,
            stdout.Add,
            stderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: env,
            cancellationToken: shutdownCts.Token);

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.True(queue.PolicyVerified);
        Assert.True(queue.Disposed);
        Assert.True(persistence.Disposed);
        Assert.True(callbackCancelled.Task.IsCompletedSuccessfully);
        Assert.Equal(0, queue.AckAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FeedbackWorkerHost_ValidateConfigOnly_EnabledRemote_ValidatesAndExitsWithoutCreatingClientsOrGenericHost(bool windowsServiceMode)
    {
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;
        var stdout = new List<string>();
        var stderr = new List<string>();

        const string secretPassword = "super-secret-db-password-mlr0326";
        Dictionary<string, string?> env = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: $"Host=db.example.invalid;Database=mailer;Username=mailer;Password={secretPassword};SslMode=Require");
        env["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        string[] args = windowsServiceMode
            ? [FeedbackWorkerHost.ValidateConfigOnlyFlag, FeedbackWorkerHost.WindowsServiceFlag]
            : [FeedbackWorkerHost.ValidateConfigOnlyFlag];

        int exitCode = await FeedbackWorkerHost.RunAsync(
            args,
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            stdout.Add,
            stderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: env,
            cancellationToken: CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
        Assert.Contains(
            stdout,
            line => line.Contains("validated configuration", StringComparison.Ordinal) &&
                    line.Contains("Successful validation does not imply live connectivity.", StringComparison.Ordinal));
        Assert.DoesNotContain(stdout, line => line.Contains(secretPassword, StringComparison.Ordinal));
        Assert.DoesNotContain(stdout, line => line.Contains("Host=db.example.invalid", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(FeedbackWorkerHost.ValidateConfigOnlyFlag, FeedbackWorkerHost.ValidateConfigOnlyFlag)]
    [InlineData(FeedbackWorkerHost.ValidateConfigOnlyFlag, "--VALIDATE-CONFIG-ONLY")]
    [InlineData("--validate-config-only=true", null)]
    [InlineData("--validate-config-only=false", null)]
    [InlineData("--validate-config-only=", null)]
    public async Task FeedbackWorkerHost_ValidateConfigOnly_Rejects_Duplicate_And_Value_Forms_Before_Clients(string firstArg, string? secondArg)
    {
        string[] args = secondArg is null ? [firstArg] : [firstArg, secondArg];
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;
        var stdout = new List<string>();
        var stderr = new List<string>();

        Dictionary<string, string?> env = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        env["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        int exitCode = await FeedbackWorkerHost.RunAsync(
            args,
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            stdout.Add,
            stderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: env);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
    }

    [Fact]
    public async Task FeedbackWorkerHost_ValidateConfigOnly_FailsClosed_On_InvalidInput_LiveEnabledLocal_And_UnsupportedPlatform()
    {
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;

        Dictionary<string, string?> missingQueueEnv = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        missingQueueEnv.Remove("Mailer__Feedback__QueueUrl");
        missingQueueEnv["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var invalidStderr = new List<string>();
        int invalidExit = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.ValidateConfigOnlyFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            invalidStderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: missingQueueEnv);

        Assert.Equal(2, invalidExit);
        Assert.NotEmpty(invalidStderr);
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);

        Dictionary<string, string?> localEnabledEnv = CreateEnvironmentSettings(
            runtimeMode: "Local",
            connectionString: "Host=127.0.0.1;Database=mailer;Username=mailer;SslMode=Disable");
        localEnabledEnv["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var localStderr = new List<string>();
        int localExit = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.ValidateConfigOnlyFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            localStderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: localEnabledEnv);

        Assert.Equal(2, localExit);
        Assert.Contains(localStderr, msg => msg.Contains("requires RuntimeMode=Remote", StringComparison.Ordinal));
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);

        Dictionary<string, string?> validRemoteEnv = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        validRemoteEnv["Mailer__Feedback__LiveProviderRouteEnabled"] = "true";

        var platformStderr = new List<string>();
        int platformExit = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.ValidateConfigOnlyFlag, FeedbackWorkerHost.WindowsServiceFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            _ => { },
            platformStderr.Add,
            isWindowsPlatform: () => false,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: validRemoteEnv);

        Assert.Equal(2, platformExit);
        Assert.Contains(platformStderr, msg => msg.Contains("only supported on Windows", StringComparison.Ordinal));
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
    }

    [Fact]
    public async Task FeedbackWorkerHost_ValidateConfigOnly_Preserves_DefaultOff_Safeguard()
    {
        var queueFactoryCalls = 0;
        var persistenceFactoryCalls = 0;
        var stdout = new List<string>();
        var stderr = new List<string>();

        Dictionary<string, string?> env = CreateEnvironmentSettings(
            runtimeMode: "Remote",
            connectionString: "Host=db.example.invalid;Database=mailer;Username=mailer;SslMode=Require");
        env["Mailer__Feedback__LiveProviderRouteEnabled"] = "false";

        int exitCode = await FeedbackWorkerHost.RunAsync(
            [FeedbackWorkerHost.ValidateConfigOnlyFlag],
            _ =>
            {
                queueFactoryCalls++;
                return new FakeHostQueue();
            },
            _ =>
            {
                persistenceFactoryCalls++;
                return new FakeHostPersistence();
            },
            TimeProvider.System,
            stdout.Add,
            stderr.Add,
            isWindowsPlatform: () => true,
            isWindowsServiceProcess: () => false,
            contentRootPath: Path.GetTempPath(),
            environmentVariables: env);

        Assert.Equal(0, exitCode);
        Assert.Empty(stderr);
        Assert.Equal(0, queueFactoryCalls);
        Assert.Equal(0, persistenceFactoryCalls);
        Assert.Contains(
            stdout,
            line => line.Contains("live provider route is disabled at release. Halting safely before creating AWS clients.", StringComparison.Ordinal));
    }

    private static Dictionary<string, string?> CreateEnvironmentSettings(string runtimeMode, string connectionString) =>
        new(StringComparer.Ordinal)
        {
            ["Mailer__Feedback__RuntimeMode"] = runtimeMode,
            ["Mailer__Feedback__Region"] = Region,
            ["Mailer__Feedback__QueueUrl"] = QueueUrl,
            ["Mailer__Feedback__TopicArn"] = TopicArn,
            ["Mailer__Feedback__ConfigurationSet"] = ConfigSet,
            ["Mailer__Feedback__TenantId"] = TenantId,
            ["Mailer__Feedback__AppId"] = AppId,
            ["Mailer__Feedback__StreamId"] = StreamId,
            ["Mailer__Feedback__RouteVersionId"] = RouteVersionId,
            ["Mailer__Feedback__HandoffNamespace"] = HandoffNamespace,
            ["Mailer__Feedback__CallbackNamespace"] = CallbackNamespace,
            ["Mailer__Feedback__ConnectionString"] = connectionString
        };

    private sealed class FakeHostQueue : ISesFeedbackQueue, IDisposable
    {
        private readonly Queue<SesFeedbackQueueMessage> _messages = new();
        public bool PolicyVerified { get; private set; }
        public bool Disposed { get; private set; }
        public int AckAttempts { get; private set; }

        public void Enqueue(SesFeedbackQueueMessage message) => _messages.Enqueue(message);

        public Task VerifyExclusiveSnsPolicyAsync(CancellationToken cancellationToken)
        {
            PolicyVerified = true;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SesFeedbackQueueMessage>> ReceiveAsync(CancellationToken cancellationToken)
        {
            var batch = new List<SesFeedbackQueueMessage>();
            while (_messages.Count > 0)
            {
                batch.Add(_messages.Dequeue());
            }

            return Task.FromResult<IReadOnlyList<SesFeedbackQueueMessage>>(batch);
        }

        public Task AcknowledgeAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            AckAttempts++;
            return Task.CompletedTask;
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeHostPersistence : ISesFeedbackPersistence
    {
        public bool Disposed { get; private set; }
        public Func<DeliveryEvent, CancellationToken, Task<CallbackWriteStatus>>? OnRecordCallback { get; set; }
        public Func<Guid, (Guid MessageId, Guid RecipientId)?>? OnResolveReceipt { get; set; }

        public Task<(Guid MessageId, Guid RecipientId)?> ResolveAcceptedReceiptAsync(
            Guid attemptId, string providerReceiptId, string destinationAddress, CancellationToken cancellationToken) =>
            Task.FromResult(OnResolveReceipt?.Invoke(attemptId));

        public Task<CallbackWriteStatus> RecordCallbackAsync(DeliveryEvent callback, CancellationToken cancellationToken) =>
            OnRecordCallback is not null
                ? OnRecordCallback(callback, cancellationToken)
                : Task.FromResult(CallbackWriteStatus.Recorded);

        public Task<bool> HasAuthoritativeHandoffAsync(
            string tenantId,
            Guid messageId,
            Guid recipientId,
            Guid attemptId,
            string routeVersionId,
            string handoffNamespace,
            CancellationToken cancellationToken) =>
            Task.FromResult(false);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
