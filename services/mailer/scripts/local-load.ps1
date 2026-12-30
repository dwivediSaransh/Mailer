<#
.SYNOPSIS
    Measure durable Mailer intake in the existing isolated local PostgreSQL fixture.
.DESCRIPTION
    Runs a private loopback Kestrel host with the real intake, authentication, quota, and
    persistence components. No worker or delivery transport is registered. The default
    scenario offers 10 requests per second for 30 minutes, then 50 per second for 10 seconds.
    Shorter durations are suitable for smoke checks. A phase stops once it can no longer pass,
    drains submitted requests, and reports the stop reason and persistence counts in JSON.
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 1800)][int]$SustainedSeconds = 1800,
    [ValidateRange(1, 10)][int]$BurstSeconds = 10
)

$ErrorActionPreference = 'Stop'
$services = Split-Path -Parent $PSScriptRoot
$repo = [IO.Path]::GetFullPath((Join-Path $services '../..'))
$state = (Resolve-Path -LiteralPath (Join-Path $repo 'autopilot/.state/mailer')).Path
$scratch = Join-Path $state ('local-load-' + [guid]::NewGuid().ToString('N'))
$testProject = [Security.SecurityElement]::Escape((Join-Path $services 'tests/Mailer.Tests/Mailer.Tests.csproj'))

$dockerHost = if ($env:DOCKER_HOST) { $env:DOCKER_HOST } else { docker context inspect --format '{{.Endpoints.docker.Host}}' }
if ($LASTEXITCODE -or $dockerHost -notmatch '^(npipe:/{4}\./pipe/[^\s]+|unix:///[\w./-]+)$') {
    throw 'The Mailer load scenario requires a local Docker socket.'
}

$result = 1
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    @"
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <IsTestProject>false</IsTestProject>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$testProject" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $scratch 'LocalLoad.csproj') -Encoding utf8

    @'
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Mailer.Api.Endpoints;
using Mailer.Api.Security;
using Mailer.Application.Intake;
using Mailer.Application.Status;
using Mailer.Application.Templates;
using Mailer.Domain.Security;
using Mailer.Domain.Templates;
using Mailer.Domain.Tenancy;
using Mailer.Domain.Usage;
using Mailer.Persistence.PostgreSql;
using Mailer.Tests;
using Mailer.Tests.Fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32.SafeHandles;
using Npgsql;

if (args.Length != 2 || !int.TryParse(args[0], out int sustained) || sustained is < 1 or > 1800
    || !int.TryParse(args[1], out int burst) || burst is < 1 or > 10)
    return 2;

// SetThreadExecutionState is thread-scoped. Keep the initiating thread until the run and fixture
// cleanup finish. The request expires when this process exits, including on abnormal termination.
bool keepAwake = OperatingSystem.IsWindows();
if (keepAwake && !WindowsSleepGuard.Begin())
{
    Console.Error.WriteLine("Unable to keep Windows awake for the load benchmark.");
    return 2;
}
try
{
    return RunAsync(sustained, burst).GetAwaiter().GetResult();
}
finally
{
    if (keepAwake)
        WindowsSleepGuard.End();
}

static async Task<int> RunAsync(int sustained, int burst)
{
    // Prevent a caller-supplied connection from pointing the fixture at a different system.
    Environment.SetEnvironmentVariable(PostgresFixture.ConnectionStringEnvironmentVariable, null);
    var fixture = new IntakeMigrationFixture();
    try
    {
        await fixture.InitializeAsync();
        await fixture.ExecuteAsync(fixture.ReadMigration("004_quota.sql"));
        await fixture.ResetAsync();

        var scope = Scope.Create(TenantId.Create("acme"), AppId.Create("billing"), StreamId.Create("transactional"));
        const string senderId = "11111111-1111-1111-1111-111111111111";
        var connection = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Pooling = true,
            MaxPoolSize = 32
        }.ConnectionString;
        var rawKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultSchemeName)
            .AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationOptions.DefaultSchemeName, _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddDbContext<MailerDbContext>(options => options.UseNpgsql(connection));
        builder.Services.AddSingleton<IApiCredentialLookup>(new FixtureCredential(ApiCredential.Create(Guid.NewGuid(), scope, rawKey)));
        builder.Services.AddSingleton<ISenderIdentityLookup>(new FixtureSender(senderId, SenderIdentity.Create(scope, SenderVerificationStatus.Verified, "dkim")));
        builder.Services.AddSingleton<ITemplateVersionReader>(new FixtureTemplate(scope));
        builder.Services.AddSingleton(new RenderSnapshotService());
        builder.Services.AddScoped<IntakeStore>();
        builder.Services.AddScoped<QuotaReservationStore>();
        builder.Services.AddScoped<IIntakeStore, FixtureIntake>();
        builder.Services.AddScoped<IIntakeTransaction, FixtureTransaction>();
        builder.Services.AddScoped<IIntakeQuota, FixtureQuota>();
        builder.Services.AddScoped<IMessageStatusReader, FixtureStatus>();
        builder.Services.AddScoped(services => new MessageIntakeService(
            services.GetRequiredService<ISenderIdentityLookup>(), services.GetRequiredService<IIntakeStore>(),
            services.GetRequiredService<IIntakeQuota>(), services.GetRequiredService<ITemplateVersionReader>(),
            services.GetRequiredService<RenderSnapshotService>(), IntakeLimits.Default, RecipientValidationMode.Local,
            services.GetRequiredService<IIntakeTransaction>()));

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMessageIntakeEndpoints();
        await app.StartAsync();
        var address = new Uri(app.Urls.Single());
        if (!IPAddress.TryParse(address.Host, out var bound) || !IPAddress.IsLoopback(bound))
            throw new InvalidOperationException("The fixture listener must use a numeric loopback address.");

        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = address,
            Timeout = Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationOptions.DefaultHeaderName, rawKey);
        var body = new
        {
            senderIdentityId = senderId,
            recipients = new[] { new { address = "load@example.invalid" } },
            templateId = "load-welcome",
            templateVersion = 1,
            variables = new { name = "Load fixture" }
        };

        const int warmupCount = 3;
        for (int index = 0; index < warmupCount; index++)
        {
            var warmup = await SendAsync(client, body, TimeSpan.FromSeconds(30));
            if (!warmup.Accepted)
                throw new InvalidOperationException($"Fixture warmup failed with HTTP status {warmup.Status}.");
        }

        var steady = await MeasureAsync(client, body, "sustained", sustained, 10);
        var spike = steady.Passed ? await MeasureAsync(client, body, "burst", burst, 50) : null;
        var accepted = warmupCount + steady.Accepted + (spike?.Accepted ?? 0);
        var messages = await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_messages;");
        var recipients = await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_recipients;");
        var outbox = await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_outbox;");
        var reservations = await fixture.ScalarAsync<long>("SELECT count(*) FROM mailer_quota_reservations;");
        var persisted = messages == accepted && recipients == accepted && outbox == accepted && reservations == accepted;
        var passed = steady.Passed && spike is { Passed: true } && persisted;
        Console.WriteLine(JsonSerializer.Serialize(new { sustained = steady, burst = spike, warmup = warmupCount,
            messages, recipients, outbox, reservations, persisted, passed }));
        return passed ? 0 : 1;
    }
    finally
    {
        if (fixture.Fixture is not null && !string.IsNullOrEmpty(fixture.ConnectionString))
            await fixture.DisposeAsync();
    }
}

static Task<Phase> MeasureAsync(HttpClient client, object body, string name, int seconds, int rate)
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        return MeasurePhaseAsync(client, body, name, seconds, rate, null);

    return Task.Factory.StartNew(async () =>
    {
        using var timer = new WindowsSlotTimer();
        return await MeasurePhaseAsync(client, body, name, seconds, rate, timer);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
}

static async Task<Phase> MeasurePhaseAsync(
    HttpClient client, object body, string name, int seconds, int rate, WindowsSlotTimer? timer)
{
    const int maxInFlight = 32;
    const double latencyLimitMilliseconds = 300;
    int offered = seconds * rate;
    int maximumSlowRequests = offered - (int)Math.Ceiling(offered * 0.95);
    var tasks = new List<Task<Sample>>(offered);
    var pending = new List<Task<Sample>>(maxInFlight);
    double interval = 1000d / rate;
    var clock = Stopwatch.StartNew();
    double lastSlot = 0;
    double longestSchedulingGap = 0;
    int schedulerMisses = 0;
    int senderCapacityMisses = 0;
    int peakInFlight = 0;
    int slowRequests = 0;
    string? stopReason = null;
    for (int slot = 0; slot < offered; slot++)
    {
        double scheduled = slot * interval;
        double remaining;
        while ((remaining = scheduled - clock.Elapsed.TotalMilliseconds) > 0)
        {
            if (timer is not null)
                timer.WaitUntilDue(remaining);
            else if (remaining > 2)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, remaining - 4)));
            else
                Thread.SpinWait(32);
        }

        double elapsed = clock.Elapsed.TotalMilliseconds;
        longestSchedulingGap = Math.Max(longestSchedulingGap, elapsed - lastSlot);
        lastSlot = elapsed;
        // A suspended host or stalled scheduler cannot produce a qualified load window.
        if (longestSchedulingGap > 5_000)
        {
            stopReason = "scheduler-interrupted";
            break;
        }

        // There is no catch-up queue after a missed slot or a saturated sender.
        if (elapsed >= scheduled + interval)
        {
            schedulerMisses++;
            stopReason = "scheduler-missed-slot";
            break;
        }

        for (int index = pending.Count - 1; index >= 0; index--)
        {
            if (!pending[index].IsCompleted)
                continue;

            var sample = await pending[index];
            pending.RemoveAt(index);
            if (!sample.Accepted)
            {
                stopReason = "request-failed";
                break;
            }
            if (sample.Milliseconds > latencyLimitMilliseconds && ++slowRequests > maximumSlowRequests)
            {
                stopReason = "latency-target-unreachable";
                break;
            }
        }
        if (stopReason is not null)
            break;

        if (pending.Count == maxInFlight)
        {
            senderCapacityMisses++;
            stopReason = "sender-capacity-missed-slot";
            break;
        }

        var request = SendAsync(client, body, TimeSpan.FromSeconds(30));
        tasks.Add(request);
        pending.Add(request);
        peakInFlight = Math.Max(peakInFlight, pending.Count);
    }

    var samples = await Task.WhenAll(tasks);
    var durations = samples.Select(sample => sample.Milliseconds).Order().ToArray();
    double? p95 = durations.Length == 0 ? null : durations[(int)Math.Ceiling(durations.Length * 0.95) - 1];
    int accepted = samples.Count(sample => sample.Accepted);
    int missed = offered - samples.Length;
    int unattemptedAfterStop = missed - schedulerMisses - senderCapacityMisses;
    double elapsedSeconds = clock.Elapsed.TotalSeconds;
    bool interrupted = longestSchedulingGap > 5_000 || elapsedSeconds > seconds + 35;
    return new Phase(name, seconds, rate, offered, samples.Length, accepted, missed,
        schedulerMisses, senderCapacityMisses, interrupted ? unattemptedAfterStop : 0, peakInFlight,
        unattemptedAfterStop, stopReason,
        Math.Round(samples.Length / (double)seconds, 2), elapsedSeconds, p95, longestSchedulingGap, interrupted,
        samples.Where(sample => !sample.Accepted).GroupBy(sample => sample.Status).ToDictionary(group => group.Key, group => group.Count()),
        !interrupted && missed == 0 && accepted == offered && p95 is <= latencyLimitMilliseconds);
}

static async Task<Sample> SendAsync(HttpClient client, object body, TimeSpan timeout)
{
    using var request = new HttpRequestMessage(HttpMethod.Post, MessageIntakeEndpoints.Path)
    {
        Content = System.Net.Http.Json.JsonContent.Create(body)
    };
    request.Headers.Add("Idempotency-Key", "fixture-load-" + Guid.NewGuid().ToString("N"));
    using var deadline = new CancellationTokenSource(timeout);
    var start = Stopwatch.GetTimestamp();
    try
    {
        using var response = await client.SendAsync(request, deadline.Token);
        return new Sample((int)response.StatusCode, response.StatusCode == HttpStatusCode.Accepted,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }
    catch (OperationCanceledException) { return new Sample(0, false, Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
    catch (HttpRequestException) { return new Sample(-1, false, Stopwatch.GetElapsedTime(start).TotalMilliseconds); }
}

sealed record Sample(int Status, bool Accepted, double Milliseconds);
sealed record Phase(string Name, int Seconds, int TargetPerSecond, int Offered, int Sent, int Accepted,
    int Missed, int SchedulerMisses, int SenderCapacityMisses, int InterruptedSlots, int PeakInFlight,
    int UnattemptedAfterStop, string? StopReason,
    double ObservedPerSecond, double ElapsedSeconds, double? P95Milliseconds,
    double LongestSchedulingGapMilliseconds, bool Interrupted, IReadOnlyDictionary<int, int> Failures, bool Passed);

// A process-local, one-shot timer on the sender thread. It leaves the host timer resolution
// alone and cannot change the slot deadlines or the accounting for missed requests.
sealed class WindowsSlotTimer : WaitHandle
{
    private const uint HighResolution = 0x00000002;
    private const uint SynchronizeAndSetTimer = 0x00100002;

    public WindowsSlotTimer()
    {
        SafeWaitHandle timer = CreateWaitableTimerExW(IntPtr.Zero, null, HighResolution, SynchronizeAndSetTimer);
        if (timer.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            timer.Dispose();
            throw new Win32Exception(error);
        }

        SafeWaitHandle = timer;
    }

    public void WaitUntilDue(double milliseconds)
    {
        long dueTime = -Math.Max(1L, (long)Math.Ceiling(milliseconds * TimeSpan.TicksPerMillisecond));
        if (!SetWaitableTimer(SafeWaitHandle, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!WaitOne(TimeSpan.FromSeconds(5)))
            throw new TimeoutException("The Windows load sender timer did not signal.");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(
        IntPtr attributes, string? name, uint flags, uint desiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        SafeWaitHandle timer, ref long dueTime, int period, IntPtr completion, IntPtr argument,
        [MarshalAs(UnmanagedType.Bool)] bool resume);
}

static class WindowsSleepGuard
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 0x00000001;

    public static bool Begin() => SetThreadExecutionState(Continuous | SystemRequired) != 0;

    public static void End() => SetThreadExecutionState(Continuous);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetThreadExecutionState(uint flags);
}

sealed class FixtureCredential(ApiCredential credential) : IApiCredentialLookup
{
    public ApiCredential? FindByPresentedKey(string? key) => credential.MatchesKey(key) ? credential : null;
}

sealed class FixtureSender(string senderId, SenderIdentity value) : ISenderIdentityLookup
{
    public bool TryGet(string? id, out SenderIdentity identity)
    {
        identity = id == senderId ? value : default;
        return identity != default;
    }
}

sealed class FixtureTemplate : ITemplateVersionReader
{
    private readonly TemplateVersion _version;
    private readonly TemplateVariableSchema _schema = TemplateVariableSchema.Create(
        new[] { TemplateVariableDefinition.Create("name", TemplateVariableType.String, true, 200) });

    public FixtureTemplate(Scope scope)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-3);
        var definition = TemplateDefinition.Create("load-welcome", scope, now);
        var draft = TemplateVersion.CreateDraft(definition, 1, "Hello {{name}}", now.AddMinutes(1));
        _version = TemplateVersion.Publish(draft, "fixture", scope, now.AddMinutes(2));
    }

    public Task<TemplateVersion?> GetPublishedVersionAsync(string id, int version, CancellationToken ct = default) =>
        Task.FromResult<TemplateVersion?>(id == "load-welcome" && version == 1 ? _version : null);

    public Task<TemplateVariableSchema?> GetSchemaAsync(string id, int version, CancellationToken ct = default) =>
        Task.FromResult<TemplateVariableSchema?>(id == "load-welcome" && version == 1 ? _schema : null);
}

sealed class FixtureIntake(IntakeStore store) : IIntakeStore
{
    public async Task<IntakeResult> SubmitAsync(IntakeCommand command, CancellationToken ct = default)
    {
        var result = await store.SubmitAsync(command.Message, command.IdempotencyKey, command.KeyExpiresAt, command.Now, ct);
        return new IntakeResult(result.MessageId, result.ContentHash, result.ObservedAt, result.Decision switch
        {
            IntakeStoreDecision.Accepted => IntakeDecision.Accepted,
            IntakeStoreDecision.Duplicate => IntakeDecision.Duplicate,
            _ => IntakeDecision.Conflict
        });
    }
}

sealed class FixtureTransaction(IntakeStore store) : IIntakeTransaction
{
    public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> action, Func<T, bool> shouldCommit,
        CancellationToken ct = default) => store.ExecuteInTransactionAsync(action, shouldCommit, ct);
}

sealed class FixtureQuota(QuotaReservationStore store) : IIntakeQuota
{
    public Task<QuotaReservationResult> ReserveAsync(Scope scope, string key, int units, DateTimeOffset now,
        CancellationToken ct = default) => store.ReserveAsync(scope, key, units, 18_503, now, ct);
}

sealed class FixtureStatus(MailerDbContext db) : IMessageStatusReader
{
    public async Task<MessageStatus?> ReadAsync(MessageStatusQuery query, CancellationToken ct = default)
    {
        var result = await new MessageStatusReader(db).ReadAsync(query.MessageId, query.Tenant, query.App, ct);
        return result is null ? null : new MessageStatus(result.MessageId, result.Recipients.Select(row => new RecipientStatus
        {
            MessageId = row.MessageId, RecipientId = row.RecipientId, Status = row.Status,
            LastAttemptId = row.LastAttemptId, UpdatedAt = row.UpdatedAt
        }).ToList());
    }
}
'@ | Set-Content -LiteralPath (Join-Path $scratch 'Program.cs') -Encoding utf8

    & dotnet build (Join-Path $scratch 'LocalLoad.csproj') --configuration Release --nologo -m:2 -v quiet
    $result = $LASTEXITCODE
    if ($result -eq 0) {
        & dotnet (Join-Path $scratch 'bin/Release/net11.0/LocalLoad.dll') $SustainedSeconds $BurstSeconds
        $result = $LASTEXITCODE
    }
}
finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    if ($resolved.StartsWith($state + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path -Leaf $resolved) -match '^local-load-[0-9a-f]{32}$' -and
        -not ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
exit $result
