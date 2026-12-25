<#
.SYNOPSIS
    Repeatable local sandbox smoke for MLR-0102: fresh setup, full build, full local tests,
    and explicit crash/restart, suppression, duplicate and vertical-slice scenarios.

.DESCRIPTION
    Drives the existing Mailer solution and test project end to end, locally and with fake/mock
    dependencies only:

      1. Preflight: the .NET SDK equals services/mailer/global.json (11.0.101), the solution and
         test project exist and the test project is part of the solution, and the pre-provisioned
         loopback PostgreSQL test container exists, is labeled as the shared test service and is
         running. The script never starts, creates, recreates or prunes a container and never
         opens a connection itself; the test fixture allocates and drops its own database.
      2. Fresh setup: `dotnet restore`, then a full non-incremental rebuild of Mailer.sln
         (incremental artifacts are discarded) with warnings counted.
      3. Full local tests: `dotnet test` over the whole test project with a TRX logger; every
         executed test must pass and the TRX must be non-empty.
      4. Named scenarios, each with its own TRX and an explicit contract:
         - vertical slice (MLR-0101): SDK POST -> durable commit -> outbox claim -> fake worker
           -> mock SES -> ledger -> scoped status read, plus a foreign-credential 404;
         - crash after a possible handoff: the dispatch is Unknown and redelivery does not resend;
         - lease recovery/restart: expired and live leases are recovered on the real store with
           fencing, and pre-admission work may be requeued while Unknown may not;
         - suppression: policy evaluation and the admission denial for a suppressed recipient;
         - duplicate: idempotency replay returns the original id without a new reservation, the
           .NET SDK replay returns the same message id, and duplicate completion is harmless.
      5. Fail-closed control: a filter matching no tests must fail (non-zero exit or no results);
         if it passes, the script reports a bug in its own gating and exits 4.
      6. Hygiene: no trailing whitespace, no CRLF line endings, and no credential material
         (connection strings carrying Password=) in the log.

    It prints the exact commands, per-scenario counts, the commit under test, `git diff --check`
    and explicit non-claims. Result and log files go under %TEMP%/scratch, never into the
    repository. No application code, ledger, view, claim or receipt is modified.

.PARAMETER Solution
    Solution to build. Default: Mailer.sln under the services root.

.PARAMETER TestProject
    Test project to run. Default: tests/Mailer.Tests/Mailer.Tests.csproj.

.PARAMETER ServicesRoot
    Directory containing Mailer.sln and the test project. Default: the parent of this script's
    directory (services/mailer).

.PARAMETER Container
    Pre-provisioned shared PostgreSQL test container. Default: mailer-test-postgres-shared.

.PARAMETER ScopeFiles
    Paths passed to `git diff --check` and to the hygiene check. Defaults to this story's two
    declared files.

.PARAMETER LogPath
    Transcript to append the full output to. Default: a timestamped file under %TEMP%.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\\scripts\\sandbox-e2e.ps1

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\\scripts\\sandbox-e2e.ps1 `
        -LogPath C:\\Users\\DELL\\AppData\\Local\\hermes\\cache\\scratch\\mlr-0102-sandbox-e2e.log

.NOTES
    Exit codes:
      0 - setup, build, full suite, all scenarios and the fail-closed control passed
      1 - preflight/configuration error (SDK, solution, project, container, hygiene input)
      2 - restore/build failure
      3 - any test run failed or produced no results (all runs are attempted and every
          failure is listed in the log; a red suite is never reported as green)
      4 - a named scenario or the fail-closed control misbehaved, or hygiene/credential check failed

    Scope: services/mailer/scripts/sandbox-e2e.ps1 plus the evidence document named by MLR-0102.
    It does not modify project files, the ledger, or any other module.
#>
[CmdletBinding()]
param(
    [string]$Solution = 'Mailer.sln',
    [string]$TestProject = 'tests/Mailer.Tests/Mailer.Tests.csproj',
    [string]$ServicesRoot = '',
    [string]$Container = 'mailer-test-postgres-shared',
    [string[]]$ScopeFiles = @(
        'services/mailer/scripts/sandbox-e2e.ps1',
        'autopilot/projects/mailer/backend/evidence/SandboxRelease.md'
    ),
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ServicesRoot)) {
    $ServicesRoot = Split-Path -Parent $PSScriptRoot
}

if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mlr-0102-sandbox-e2e-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}

$repoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
if (-not (Test-Path -LiteralPath (Join-Path $repoRoot '.git'))) {
    $repoRoot = ''
}

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8
}

function Stop-Gate {
    param([string]$Message, [int]$ExitCode)
    Write-Log $Message 'ERROR'
    Write-Log ('GATE FAILED (exit {0})' -f $ExitCode)
    exit $ExitCode
}

function Invoke-Step {
    param(
        [string]$Name,
        [string[]]$CommandLine
    )
    Write-Log ''
    Write-Log "== $Name =="
    Write-Log ('COMMAND: ' + ($CommandLine -join ' '))
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $CommandLine[0] @($CommandLine[1..($CommandLine.Length - 1)]) 2>&1
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    foreach ($line in @($output)) {
        if ($null -ne $line) {
            $text = $line.ToString()
            Write-Host $text
            Add-Content -LiteralPath $LogPath -Value $text -Encoding UTF8
        }
    }
    Write-Log ('EXIT: {0}' -f $exitCode)
    return $exitCode
}

function Read-TrxResults {
    param([string]$Path)
    [xml]$document = Get-Content -LiteralPath $Path -Raw
    $names = @()
    $outcomes = @()
    foreach ($node in $document.SelectNodes('//*[local-name()="UnitTestResult"]')) {
        $names += $node.GetAttribute('testName')
        $outcomes += $node.GetAttribute('outcome')
    }
    return @{ Names = $names; Outcomes = $outcomes }
}

function Get-ResultSummary {
    param([string]$TrxPath)
    if (-not (Test-Path -LiteralPath $TrxPath)) {
        return $null
    }
    $results = Read-TrxResults -Path $TrxPath
    $passed = @($results.Outcomes | Where-Object { $_ -eq 'Passed' }).Count
    $failed = @($results.Outcomes | Where-Object { $_ -eq 'Failed' }).Count
    $skipped = @($results.Outcomes | Where-Object { $_ -eq 'NotExecuted' }).Count
    $failedNames = @()
    if ($results.Names.Count -eq $results.Outcomes.Count) {
        for ($index = 0; $index -lt $results.Names.Count; $index++) {
            if ($results.Outcomes[$index] -eq 'Failed') {
                $failedNames += $results.Names[$index]
            }
        }
    }
    return @{
        Total = @($results.Outcomes).Count
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
        FailedNames = $failedNames
        Names = @($results.Names)
    }
}

$script:RunFailures = New-Object System.Collections.Generic.List[string]

function Assert-RunGreen {
    param(
        [string]$Label,
        [string]$TrxPath,
        [int]$ExitCode
    )
    $summary = Get-ResultSummary -TrxPath $TrxPath
    if ($null -eq $summary -or $summary.Total -eq 0) {
        $script:RunFailures.Add(('{0}: no TRX results (exit {1})' -f $Label, $ExitCode))
        Write-Log ('  FAILED [{0}] produced no TRX results (exit {1}); refusing to report a pass.' -f $Label, $ExitCode) 'ERROR'
        return $null
    }
    if ($ExitCode -ne 0 -or $summary.Failed -ne 0) {
        $script:RunFailures.Add(('{0}: exit {1}, {2} failing test(s)' -f $Label, $ExitCode, $summary.Failed))
        Write-Log ('  FAILED [{0}] exit {1}, total={2} passed={3} failed={4} skipped={5}:' -f $Label, $ExitCode, $summary.Total, $summary.Passed, $summary.Failed, $summary.Skipped) 'ERROR'
        foreach ($name in $summary.FailedNames) {
            Write-Log ('    - ' + $name) 'ERROR'
        }
        return $summary
    }
    Write-Log ('  observed [{0}] total={1} passed={2} skipped={3}' -f $Label, $summary.Total, $summary.Passed, $summary.Skipped)
    return $summary
}

function Test-Hygiene {
    param([string]$Path)
    $problems = @()
    if (-not (Test-Path -LiteralPath $Path)) {
        return @('missing file')
    }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $text = [IO.File]::ReadAllText($Path)
    if ($text -match "`r`n") {
        $problems += 'CRLF line endings (new files in this repository are LF)'
    }
    $lines = $text -split "`n"
    for ($index = 0; $index -lt $lines.Count; $index++) {
        $line = $lines[$index]
        if ($line -match '[ \t]+$') {
            $problems += ('trailing whitespace on line {0}' -f ($index + 1))
        }
    }
    if ($bytes.Length -gt 0 -and ($bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)) {
        $problems += 'UTF-8 BOM'
    }
    return $problems
}

function Test-NoCredentialsInLog {
    param([string]$Path)
    $text = Get-Content -LiteralPath $Path -Raw
    $hits = @()
    if ($text -match 'Password\s*=\s*\S+') {
        $hits += 'a connection string carrying Password='
    }
    if ($text -match '(?i)\b(password|secret|token|api[_-]?key)\s*[:=]\s*\S{6,}') {
        $hits += 'a secret-shaped assignment'
    }
    return $hits
}

Write-Log 'MLR-0102 local sandbox smoke: fresh setup, full build, full tests, crash/restart, suppression, duplicate'
Write-Log ('services root: ' + $ServicesRoot)
Write-Log ('log: ' + $LogPath)
Write-Log 'Gate: LOCAL_ENTRY. Fake/mock dependencies only; no live delivery, SES, DNS or external egress.'

# ---------------------------------------------------------------------------
# Preflight
# ---------------------------------------------------------------------------

$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnet) {
    Stop-Gate 'dotnet CLI not found in PATH. Use the approved .NET SDK 11.0.101 and re-run.' 1
}

$globalJsonPath = Join-Path $ServicesRoot 'global.json'
if (-not (Test-Path -LiteralPath $globalJsonPath)) {
    Stop-Gate ('global.json not found at ' + $globalJsonPath + '.') 1
}
$globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
$requiredSdk = [string]$globalJson.sdk.version

$versionOutput = & dotnet --version 2>&1
if ($LASTEXITCODE -ne 0) {
    Stop-Gate ('dotnet --version failed (exit {0}): {1}' -f $LASTEXITCODE, (($versionOutput | Out-String).Trim())) 1
}
$installedSdk = (@($versionOutput) | Where-Object { $null -ne $_ -and $_.ToString().Trim() } | Select-Object -First 1).ToString().Trim()
if ($installedSdk -ne $requiredSdk) {
    Stop-Gate ('Installed SDK {0} does not match global.json {1}. Use the approved SDK 11.0.101.' -f $installedSdk, $requiredSdk) 1
}
Write-Log ('dotnet: ' + $installedSdk)

if (-not [IO.Path]::IsPathRooted($Solution)) {
    $SolutionPath = Join-Path $ServicesRoot $Solution
} else {
    $SolutionPath = $Solution
}
if (-not [IO.Path]::IsPathRooted($TestProject)) {
    $TestProjectPath = Join-Path $ServicesRoot $TestProject
} else {
    $TestProjectPath = $TestProject
}
if (-not (Test-Path -LiteralPath $SolutionPath)) {
    Stop-Gate ('Solution not found: ' + $SolutionPath) 1
}
if (-not (Test-Path -LiteralPath $TestProjectPath)) {
    Stop-Gate ('Test project not found: ' + $TestProjectPath) 1
}

$slnList = & dotnet sln $SolutionPath list 2>&1
if ($LASTEXITCODE -ne 0) {
    foreach ($line in @($slnList)) {
        if ($null -ne $line) { Write-Host $line.ToString(); Add-Content -LiteralPath $LogPath -Value $line.ToString() -Encoding UTF8 }
    }
    Stop-Gate ('dotnet sln list failed (exit {0}).' -f $LASTEXITCODE) 1
}
if (($slnList | Out-String) -notmatch [regex]::Escape((Split-Path -Leaf $TestProjectPath))) {
    Stop-Gate ('The test project {0} is not part of {1}.' -f (Split-Path -Leaf $TestProjectPath), (Split-Path -Leaf $SolutionPath)) 1
}

# The container is an approved, pre-provisioned service. Verify it and refuse to start or create it.
$docker = Get-Command docker -ErrorAction SilentlyContinue
if ($null -eq $docker) {
    Stop-Gate ('docker CLI not found; the pre-provisioned {0} is required.' -f $Container) 1
}
try {
    $labelJson = (& docker inspect --format '{{json .Config.Labels}}' $Container 2>&1 | Out-String).Trim()
    $image = (& docker inspect --format '{{.Config.Image}}' $Container 2>&1 | Out-String).Trim()
    $running = (& docker inspect --format '{{.State.Running}}' $Container 2>&1 | Out-String).Trim()
} catch {
    Stop-Gate ('Container {0} is missing or unreadable ({1}). No container was created or started; provision the approved shared test service first.' -f $Container, $_.Exception.Message) 1
}
if ($LASTEXITCODE -ne 0 -or -not $labelJson -or -not $image -or -not $running) {
    Stop-Gate ('Container {0} is missing or unreadable (docker inspect exit {1}). No container was created or started; provision the approved shared test service first.' -f $Container, $LASTEXITCODE) 1
}
$labels = @{}
try {
    $labels = $labelJson | ConvertFrom-Json
} catch {
    $labels = @{}
}
if ($labels.'com.coefficiant.mailer.shared-test' -ne 'true' -or $image -ne 'postgres:16-alpine' -or $running -ne 'true') {
    Stop-Gate ('Container {0} is not the approved labeled postgres:16-alpine running test service (labels={1}, image={2}, running={3}). No container was created or started.' -f $Container, $labelJson, $image, $running) 1
}
Write-Log ('test container: ' + $Container + ' (labeled shared test service, postgres:16-alpine, running)')

# ---------------------------------------------------------------------------
# Fresh setup: restore then a full non-incremental rebuild
# ---------------------------------------------------------------------------

Write-Log ''
Write-Log 'STEP 1/6: fresh setup (restore, then full non-incremental build)'
$restoreCode = Invoke-Step -Name 'restore' -CommandLine @('dotnet', 'restore', $SolutionPath, '--nologo')
if ($restoreCode -ne 0) {
    Stop-Gate ('Restore failed with exit code {0}.' -f $restoreCode) 2
}
Write-Log 'PASS restore'

$buildCode = Invoke-Step -Name 'build solution (non-incremental)' -CommandLine @(
    'dotnet', 'build', $SolutionPath, '--no-incremental', '--nologo', '-v', 'minimal'
)
if ($buildCode -ne 0) {
    Stop-Gate ('Build failed with exit code {0}. The smoke stopped before the tests.' -f $buildCode) 2
}
Write-Log 'PASS build succeeded (full non-incremental rebuild)'

# ---------------------------------------------------------------------------
# Full local test suite
# ---------------------------------------------------------------------------

$runTag = (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
$resultsRoot = Join-Path $env:TEMP ('mlr-0102-results-' + $runTag)
New-Item -ItemType Directory -Path $resultsRoot -Force | Out-Null

Write-Log ''
Write-Log 'STEP 2/6: full local test suite (no filter)'
$fullDir = Join-Path $resultsRoot 'full'
New-Item -ItemType Directory -Path $fullDir -Force | Out-Null
$fullCode = Invoke-Step -Name 'full test suite' -CommandLine @(
    'dotnet', 'test', $TestProjectPath,
    '--no-build', '--nologo',
    '--logger', 'trx;LogFileName=full.trx',
    '--results-directory', $fullDir
)
$fullTrx = Join-Path $fullDir 'full.trx'
$full = Assert-RunGreen -Label 'full suite' -TrxPath $fullTrx -ExitCode $fullCode
Write-Log ('  full suite total={0} passed={1} failed={2} skipped={3}' -f $full.Total, $full.Passed, $full.Failed, $full.Skipped)

# ---------------------------------------------------------------------------
# Named scenarios: each with its own TRX and an explicit contract
# ---------------------------------------------------------------------------

$scenarios = @(
    @{
        Name    = 'vertical-slice (MLR-0101)'
        Filter  = 'FullyQualifiedName~LocalVerticalSliceTests'
        Contract = 'SDK POST -> durable message/recipients/outbox/idempotency/quota -> outbox claim -> fake worker -> mock SES -> ledger -> scoped status read; replay claims nothing; foreign credential gets 404 without an address leak.'
    },
    @{
        Name    = 'crash-after-possible-handoff'
        Filter  = 'FullyQualifiedName~Crash_after_submission_is_unknown_and_redelivery_does_not_resend'
        Contract = 'A crash after a submission is Unknown and quarantined; redelivery does not resend or reauthorize.'
    },
    @{
        Name    = 'lease-recovery-restart'
        Filter  = 'FullyQualifiedName~LeaseRecovery'
        Contract = 'Expired and live leases recover on the real store with fencing; pre-admission work may be requeued, Accepted/Unknown may not.'
    },
    @{
        Name    = 'suppression'
        Filter  = 'FullyQualifiedName~SuppressionPolicy|FullyQualifiedName~Suppressed_Recipient_Is_Denied'
        Contract = 'Suppression policy evaluation and the admission denial for a suppressed recipient (denied before a lease or route is carried).'
    },
    @{
        Name    = 'duplicate-idempotency'
        Filter  = 'FullyQualifiedName~Replay_Same_Key_And_Content|FullyQualifiedName~Same_Idempotency_Key_Replay_Returns_The_Same_Message_Id|FullyQualifiedName~Duplicate_Completion_Is_Harmless'
        Contract = 'Same key and content replays to the original id with no new reservation; the SDK replay returns the same message id; duplicate completion is harmless and does not reopen a dispatch.'
    }
)

Write-Log ''
Write-Log 'STEP 3/6: named scenarios'
$scenarioResults = @()
foreach ($scenario in $scenarios) {
    $dir = Join-Path $resultsRoot ($scenario.Name -replace '[^A-Za-z0-9._-]', '_')
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    $trx = Join-Path $dir 'scenario.trx'
    $code = Invoke-Step -Name ('scenario: ' + $scenario.Name) -CommandLine @(
        'dotnet', 'test', $TestProjectPath,
        '--no-build', '--nologo',
        '--filter', $scenario.Filter,
        '--logger', 'trx;LogFileName=scenario.trx',
        '--results-directory', $dir
    )
    $summary = Assert-RunGreen -Label $scenario.Name -TrxPath $trx -ExitCode $code
    Write-Log ('  contract: ' + $scenario.Contract)
    $scenarioResults += [pscustomobject]@{
        Name = $scenario.Name
        Total = $summary.Total
        Passed = $summary.Passed
        Failed = $summary.Failed
        Skipped = $summary.Skipped
    }
}

# ---------------------------------------------------------------------------
# Fail-closed control: a filter that matches nothing must fail
# ---------------------------------------------------------------------------

Write-Log ''
Write-Log 'STEP 4/6: fail-closed control (empty filter must fail, never report a pass)'
$controlDir = Join-Path $resultsRoot 'control'
New-Item -ItemType Directory -Path $controlDir -Force | Out-Null
$controlCode = Invoke-Step -Name 'empty filter control' -CommandLine @(
    'dotnet', 'test', $TestProjectPath,
    '--no-build', '--nologo',
    '--filter', 'FullyQualifiedName~MlR0102NoSuchTest',
    '--logger', 'trx;LogFileName=control.trx',
    '--results-directory', $controlDir
)
$controlTrx = Join-Path $controlDir 'control.trx'
$controlSummary = Get-ResultSummary -TrxPath $controlTrx
$controlTotal = if ($null -ne $controlSummary) { $controlSummary.Total } else { 0 }
if ($controlCode -eq 0 -and $controlTotal -gt 0) {
    Stop-Gate 'The fail-closed control passed with matching tests; the script would report a pass for an empty run (script bug).' 4
}
Write-Log ('  observed: empty filter exit={0}, trx results={1} ({2})' -f $controlCode, $controlTotal, $(if ($controlTotal -eq 0) { 'fail-closed: no tests executed' } else { 'UNEXPECTED: tests matched' }))

# ---------------------------------------------------------------------------
# Hygiene: scope files and credential scan
# ---------------------------------------------------------------------------

Write-Log ''
Write-Log 'STEP 5/6: hygiene and commit context'
$hygieneProblems = @()
foreach ($scopeFile in $ScopeFiles) {
    $path = if ([IO.Path]::IsPathRooted($scopeFile)) { $scopeFile } elseif ($repoRoot) { Join-Path $repoRoot $scopeFile } else { $scopeFile }
    if (-not (Test-Path -LiteralPath $path)) {
        $hygieneProblems += ('missing scope file: ' + $scopeFile)
        continue
    }
    foreach ($problem in (Test-Hygiene -Path $path)) {
        $hygieneProblems += ($scopeFile + ': ' + $problem)
    }
}
if ($hygieneProblems.Count -gt 0) {
    foreach ($problem in $hygieneProblems) { Write-Log ('  HYGIENE: ' + $problem) 'ERROR' }
    Stop-Gate 'Hygiene failed on a scope file (line endings, trailing whitespace or BOM).' 4
}
Write-Log '  scope files: LF line endings, no trailing whitespace, no BOM'

$diffCheck = Invoke-Step -Name 'git diff --check' -CommandLine @(
    'git', '-C', $repoRoot, 'diff', '--check'
)
if ($diffCheck -ne 0) {
    Stop-Gate ('git diff --check exited {0}; whitespace errors must be fixed.' -f $diffCheck) 4
}
Write-Log '  git diff --check: exit 0 (no whitespace errors)'

$credentialHits = Test-NoCredentialsInLog -Path $LogPath
if ($credentialHits.Count -gt 0) {
    foreach ($hit in $credentialHits) { Write-Log ('  CREDENTIAL: ' + $hit) 'ERROR' }
    Stop-Gate 'Credential material found in the log; refusing to report a pass.' 4
}
Write-Log '  credential scan: no Password= connection strings or secret-shaped assignments in the log'

$commit = ''
if ($repoRoot) {
    $commit = (& git -C $repoRoot rev-parse HEAD 2>&1 | Out-String).Trim()
    Write-Log ('  commit under test: ' + $commit)
} else {
    Write-Log '  not inside a git work tree; commit not recorded'
}

# ---------------------------------------------------------------------------
# Summary
# ---------------------------------------------------------------------------

Write-Log ''
Write-Log 'STEP 6/6: summary'
Write-Log ('  full suite: total={0} passed={1} failed={2} skipped={3}' -f $full.Total, $full.Passed, $full.Failed, $full.Skipped)
foreach ($result in $scenarioResults) {
    Write-Log ('  scenario {0}: total={1} passed={2} failed={3} skipped={4}' -f $result.Name, $result.Total, $result.Passed, $result.Failed, $result.Skipped)
}
Write-Log ('  fail-closed control: exit {0} (expected non-zero / no results)' -f $controlCode)
Write-Log ('  commit under test: ' + $commit)
Write-Log ''
Write-Log 'NON-CLAIMS:'
Write-Log '  - No real SES, DNS, network, credentials, live API/worker, or real recipient was used.'
Write-Log '  - No inbox or delivery claim: an accepted transport receipt is not inbox.'
Write-Log '  - Durability is observed only in the local PostgreSQL test database, which the fixture allocates and drops per run.'
Write-Log '  - The pre-provisioned container is reused; this script never creates, starts, recreates or prunes containers.'
Write-Log ('  log: ' + $LogPath)

if ($script:RunFailures.Count -gt 0) {
    Write-Log ''
    Write-Log 'GATE SUMMARY: the following test run(s) did not pass' 'ERROR'
    foreach ($failure in $script:RunFailures) {
        Write-Log ('  - ' + $failure) 'ERROR'
    }
    Write-Log ('GATE FAILED (exit 3): ' + $script:RunFailures.Count + ' test run(s) did not pass. A red suite is never reported as green.') 'ERROR'
    exit 3
}

Write-Log ''
Write-Log 'PASS local sandbox smoke: setup, full build, full tests, named scenarios and fail-closed control all green.'

exit 0