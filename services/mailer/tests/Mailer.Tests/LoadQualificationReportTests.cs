using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Mailer.Tests;

public sealed class LoadQualificationReportTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "mailer-load-qual-tests-" + Guid.NewGuid().ToString("N"));

    public LoadQualificationReportTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public async Task CommandHelp_StatesValidMetricsAloneCannotQualifyHostOrArtifact()
    {
        var serviceRoot = FindMailerServiceRoot();
        var scriptPath = GetValidatorScriptPath(serviceRoot);

        var startInfo = CreatePowerShellStartInfo(serviceRoot);
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add($"Get-Help -Full '{scriptPath.Replace("'", "''")}' | Out-String");

        var (exitCode, stdout, stderr) = await RunProcessAsync(startInfo);

        Assert.True(exitCode == 0, $"Get-Help failed with {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.Contains("Valid metrics alone cannot qualify a host or artifact", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(300.0, 300.0, 0)]
    [InlineData(120.5, 299.99, 0)]
    [InlineData(300.01, 200.0, 1)]
    [InlineData(200.0, 300.01, 1)]
    public async Task Validator_ChecksP95ThresholdBoundaries(double sustainedP95, double burstP95, int expectedExitCode)
    {
        var report = CreateValidReport(sustainedP95: sustainedP95, burstP95: burstP95);
        var (exitCode, stdout, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.True(
            exitCode == expectedExitCode,
            $"Expected exit code {expectedExitCode}, got {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
    }

    [Theory]
    [InlineData("sustained", 0.001, 1)]
    [InlineData("burst", 0.001, 1)]
    [InlineData("sustained", 1799.899, 1)]
    [InlineData("sustained", 1799.9, 0)]
    [InlineData("burst", 9.979, 1)]
    [InlineData("burst", 9.98, 0)]
    [InlineData("sustained", 1835.0, 0)]
    [InlineData("sustained", 1835.001, 1)]
    [InlineData("burst", 45.0, 0)]
    [InlineData("burst", 45.001, 1)]
    public async Task Validator_ChecksElapsedTimeAgainstLastScheduledSlotAndDrainBound(
        string phaseName, double elapsedSeconds, int expectedExitCode)
    {
        var report = CreateValidReport();
        ((Dictionary<string, object?>)report[phaseName]!)["ElapsedSeconds"] = elapsedSeconds;

        var (exitCode, stdout, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.True(exitCode == expectedExitCode,
            $"Expected exit code {expectedExitCode}, got {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        if (expectedExitCode != 0)
            Assert.Contains("ElapsedSeconds", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sustained", 0, 1)]
    [InlineData("burst", 0, 1)]
    [InlineData("sustained", 33, 1)]
    [InlineData("burst", 33, 1)]
    [InlineData("sustained", 1, 0)]
    [InlineData("burst", 32, 0)]
    public async Task Validator_ChecksPeakInFlightAgainstGeneratorCapacity(
        string phaseName, int peakInFlight, int expectedExitCode)
    {
        var report = CreateValidReport();
        ((Dictionary<string, object?>)report[phaseName]!)["PeakInFlight"] = peakInFlight;

        var (exitCode, stdout, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.True(exitCode == expectedExitCode,
            $"Expected exit code {expectedExitCode}, got {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        if (expectedExitCode != 0)
            Assert.Contains("PeakInFlight", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sustained", 0.0, 1)]
    [InlineData("sustained", 99.9, 1)]
    [InlineData("sustained", 100.0, 0)]
    [InlineData("sustained", 199.999, 0)]
    [InlineData("sustained", 200.0, 1)]
    [InlineData("sustained", 200.001, 1)]
    [InlineData("burst", 0.0, 1)]
    [InlineData("burst", 19.9, 1)]
    [InlineData("burst", 20.0, 0)]
    [InlineData("burst", 39.999, 0)]
    [InlineData("burst", 40.0, 1)]
    [InlineData("burst", 40.001, 1)]
    public async Task Validator_ChecksLongestSchedulingGapAgainstZeroMissSlotBounds(
        string phaseName, double gap, int expectedExitCode)
    {
        var report = CreateValidReport();
        ((Dictionary<string, object?>)report[phaseName]!)["LongestSchedulingGapMilliseconds"] = gap;

        var (exitCode, stdout, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.True(exitCode == expectedExitCode,
            $"Expected exit code {expectedExitCode}, got {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        if (expectedExitCode != 0)
            Assert.Contains("LongestSchedulingGapMilliseconds", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sustained", 10.001)]
    [InlineData("sustained", 9.999)]
    [InlineData("burst", 50.001)]
    [InlineData("burst", 49.999)]
    public async Task Validator_RejectsInexactObservedRate(string phaseName, double observedRate)
    {
        var report = CreateValidReport();
        ((Dictionary<string, object?>)report[phaseName]!)["ObservedPerSecond"] = observedRate;

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.Equal(1, exitCode);
        Assert.Contains("ObservedPerSecond", stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Sent")]
    [InlineData("Accepted")]
    [InlineData("Offered")]
    public async Task Validator_RejectsInconsistentPhaseCountsDespitePassedFlags(string counter)
    {
        var report = CreateValidReport();
        var phase = (Dictionary<string, object?>)report["burst"]!;
        phase[counter] = 499;
        // A rate consistent with the fabricated Sent count cannot waive the count gate.
        phase["ObservedPerSecond"] = Math.Round((int)phase["Sent"]! / 10d, 2);

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.Equal(1, exitCode);
        Assert.Contains(counter, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validator_RejectsShortSmokeEvenWhenReportSaysPassed()
    {
        var smokeReport = new Dictionary<string, object?>
        {
            ["sustained"] = CreatePhase("sustained", seconds: 5, rate: 10, offered: 50, sent: 50, accepted: 50, p95: 45.0),
            ["burst"] = CreatePhase("burst", seconds: 2, rate: 50, offered: 100, sent: 100, accepted: 100, p95: 60.0),
            ["warmup"] = 3,
            ["messages"] = 153,
            ["recipients"] = 153,
            ["outbox"] = 153,
            ["reservations"] = 153,
            ["persisted"] = true,
            ["passed"] = true
        };

        var (exitCode, stdout, stderr) = await InvokeValidatorAsync(smokeReport, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("1800", stderr, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(stdout));
    }

    [Fact]
    public async Task Validator_RejectsAbsentBurstPhase()
    {
        var report = CreateValidReport();
        report["burst"] = null;

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("burst", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validator_RejectsInterruptedBurstPhase()
    {
        var burst = CreatePhase("burst", seconds: 10, rate: 50, offered: 500, sent: 400, accepted: 400, p95: 90.0);
        burst["Missed"] = 100;
        burst["InterruptedSlots"] = 100;
        burst["UnattemptedAfterStop"] = 100;
        burst["StopReason"] = "scheduler-interrupted";
        burst["Interrupted"] = true;
        burst["LongestSchedulingGapMilliseconds"] = 5100.0;

        var report = CreateValidReport();
        report["burst"] = burst;

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Interrupted", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(-1)]
    public async Task Validator_RejectsNonZeroOriginalExitCodeEvenWhenMetricsPass(int originalExitCode)
    {
        var report = CreateValidReport();
        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: originalExitCode);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("exit code", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("messages")]
    [InlineData("recipients")]
    [InlineData("outbox")]
    [InlineData("reservations")]
    public async Task Validator_RejectsPersistenceCounterMismatch(string counterName)
    {
        var report = CreateValidReport();
        report[counterName] = 18502;

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains(counterName, stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validator_RejectsWarmupMismatch()
    {
        var report = CreateValidReport();
        report["warmup"] = 0;

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("warmup", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validator_RejectsFailuresBucket()
    {
        var report = CreateValidReport();
        var burst = (Dictionary<string, object?>)report["burst"]!;
        burst["Failures"] = new Dictionary<string, int> { ["500"] = 1 };

        var (exitCode, _, stderr) = await InvokeValidatorAsync(report, processExitCode: 0);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Failures", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validator_RejectsMissingAndMalformedFiles()
    {
        var missingPath = Path.Combine(_tempDir, "does-not-exist.json");
        var (missingExit, _, missingErr) = await InvokeValidatorOnPathAsync(missingPath, processExitCode: 0);
        Assert.Equal(2, missingExit);
        Assert.Contains("not found", missingErr, StringComparison.OrdinalIgnoreCase);

        var malformedPath = Path.Combine(_tempDir, "malformed.json");
        await File.WriteAllTextAsync(malformedPath, "{ not valid json");
        var (malformedExit, _, malformedErr) = await InvokeValidatorOnPathAsync(malformedPath, processExitCode: 0);
        Assert.Equal(2, malformedExit);
        Assert.Contains("not valid JSON", malformedErr, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> InvokeValidatorAsync(
        Dictionary<string, object?> report,
        int processExitCode)
    {
        var reportPath = Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".json");
        var json = JsonSerializer.Serialize(report);
        await File.WriteAllTextAsync(reportPath, json);
        return await InvokeValidatorOnPathAsync(reportPath, processExitCode);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> InvokeValidatorOnPathAsync(
        string reportPath,
        int processExitCode)
    {
        var serviceRoot = FindMailerServiceRoot();
        var scriptPath = GetValidatorScriptPath(serviceRoot);

        var startInfo = CreatePowerShellStartInfo(serviceRoot);
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(scriptPath);
        startInfo.ArgumentList.Add("-ReportPath");
        startInfo.ArgumentList.Add(reportPath);
        startInfo.ArgumentList.Add("-ExitCode");
        startInfo.ArgumentList.Add(processExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));

        return await RunProcessAsync(startInfo);
    }

    private static Dictionary<string, object?> CreateValidReport(double sustainedP95 = 42.5, double burstP95 = 88.0) =>
        new()
        {
            ["sustained"] = CreatePhase("sustained", seconds: 1800, rate: 10, offered: 18000, sent: 18000, accepted: 18000, p95: sustainedP95),
            ["burst"] = CreatePhase("burst", seconds: 10, rate: 50, offered: 500, sent: 500, accepted: 500, p95: burstP95),
            ["warmup"] = 3,
            ["messages"] = 18503,
            ["recipients"] = 18503,
            ["outbox"] = 18503,
            ["reservations"] = 18503,
            ["persisted"] = true,
            ["passed"] = true
        };

    private static Dictionary<string, object?> CreatePhase(
        string name,
        int seconds,
        int rate,
        int offered,
        int sent,
        int accepted,
        double p95) =>
        new()
        {
            ["Name"] = name,
            ["Seconds"] = seconds,
            ["TargetPerSecond"] = rate,
            ["Offered"] = offered,
            ["Sent"] = sent,
            ["Accepted"] = accepted,
            ["Missed"] = 0,
            ["SchedulerMisses"] = 0,
            ["SenderCapacityMisses"] = 0,
            ["InterruptedSlots"] = 0,
            ["PeakInFlight"] = 4,
            ["UnattemptedAfterStop"] = 0,
            ["StopReason"] = null,
            ["ObservedPerSecond"] = Math.Round(sent / (double)seconds, 2),
            ["ElapsedSeconds"] = seconds - 0.02,
            ["P95Milliseconds"] = p95,
            ["LongestSchedulingGapMilliseconds"] = 1000d / rate + 2.5,
            ["Interrupted"] = false,
            ["Failures"] = new Dictionary<string, int>(),
            ["Passed"] = true
        };

    private static string GetValidatorScriptPath(string serviceRoot)
    {
        var scriptPath = Path.Combine(serviceRoot, "scripts", "verify-load-qualification-report.ps1");
        Assert.True(File.Exists(scriptPath), $"Expected validator script at '{scriptPath}'.");
        return scriptPath;
    }

    private static ProcessStartInfo CreatePowerShellStartInfo(string serviceRoot)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh",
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

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start powershell.exe.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return (process.ExitCode, stdout, stderr);
    }

    private static string FindMailerServiceRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mailer.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate services/mailer root containing Mailer.sln.");
    }
}
