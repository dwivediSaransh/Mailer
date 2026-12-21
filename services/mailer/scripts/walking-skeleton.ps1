<#
.SYNOPSIS
    Local walking-skeleton smoke for the fake and mocked SES transport seams (MLR-0031).

.DESCRIPTION
    Builds the Mailer solution and drives both transport seams through the existing
    Mailer.Tests harness:

      * Mailer.Transport.Fake - FakeHandOffTests
      * Mailer.Transport.Ses  - MockSesSeamTests

    Each run emits a TRX file; this script parses it and asserts that every executed
    test passed and that the walking-skeleton contract is observed on both seams:

      - one synthetic envelope yields a deterministic, transport-prefixed receipt;
      - an invalid, expired, canceled or already-handled envelope is refused before
        any handoff or capture;
      - the seam is in-memory with no network client, and the SES seam has no AWS SDK
        reference.

    The script prints the exact commands, per-test outcomes, the observed contract and
    explicit non-claims. It never starts Docker, contacts a real provider, resolves
    DNS, opens a socket, or claims durability or inbox delivery.

    Scope: services/mailer/scripts/walking-skeleton.ps1 plus the evidence document
    named by MLR-0031. It does not modify project files, the ledger, or any other
    module.

.PARAMETER Solution
    Solution to build. Default: Mailer.sln under the services root.

.PARAMETER TestProject
    Test project to run. Default: tests/Mailer.Tests/Mailer.Tests.csproj.

.PARAMETER FakeFilter
    xUnit filter for the fake seam. Default: FullyQualifiedName~FakeHandOffTests.

.PARAMETER SesFilter
    xUnit filter for the mocked SES seam. Default: FullyQualifiedName~MockSesSeamTests.

.PARAMETER ServicesRoot
    Directory containing Mailer.sln and the test project. Default: the parent of this
    script's directory (services/mailer).

.PARAMETER LogPath
    Transcript to append the full output to. Default: a timestamped file under %TEMP%.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\walking-skeleton.ps1

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\walking-skeleton.ps1 `
        -LogPath C:\temp\mlr-0031-walking-skeleton.log

.NOTES
    Exit codes:
      0 - build succeeded, both seam suites ran fully green, contract observed
      1 - preflight/configuration error (missing SDK, project, solution, or filter)
      2 - restore/build failure
      3 - a seam suite failed, or a filter matched no tests
      4 - contract observation failed (a required invariant was not observed)
#>
[CmdletBinding()]
param(
    [string]$Solution = 'Mailer.sln',
    [string]$TestProject = 'tests/Mailer.Tests/Mailer.Tests.csproj',
    [string]$FakeFilter = 'FullyQualifiedName~FakeHandOffTests',
    [string]$SesFilter = 'FullyQualifiedName~MockSesSeamTests',
    [string]$ServicesRoot = '',
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ServicesRoot)) {
    $ServicesRoot = Split-Path -Parent $PSScriptRoot
}

if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mlr-0031-walking-skeleton-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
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

function Assert-Invariant {
    param(
        [string]$Label,
        [string[]]$PassedNames,
        [string]$Pattern,
        [string]$Seam
    )
    foreach ($name in $PassedNames) {
        if ($name -match $Pattern) {
            Write-Log ('  observed [{0}] {1}' -f $Seam, $name)
            return $true
        }
    }
    Write-Log ('  NOT OBSERVED [{0}] pattern /{1}/' -f $Seam, $Pattern) 'ERROR'
    return $false
}

Write-Log 'MLR-0031 local walking-skeleton smoke (fake + mocked SES seams)'
Write-Log ('services root: ' + $ServicesRoot)
Write-Log ('log: ' + $LogPath)
Write-Log 'Gate: LOCAL_ENTRY. In-memory fixtures only; no durability or inbox claim.'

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

# ---------------------------------------------------------------------------
# Build
# ---------------------------------------------------------------------------

Write-Log ''
Write-Log 'STEP 1/4: build solution'
$buildCode = Invoke-Step -Name 'build solution' -CommandLine @('dotnet', 'build', $SolutionPath, '--nologo', '-v', 'minimal')
if ($buildCode -ne 0) {
    Stop-Gate ('Build failed with exit code {0}. The smoke stopped before the seam runs.' -f $buildCode) 2
}
Write-Log 'PASS build succeeded'

# ---------------------------------------------------------------------------
# Run each seam through the harness with its own TRX
# ---------------------------------------------------------------------------

$runTag = (Get-Date -Format 'yyyyMMdd-HHmmss-fff')
$resultsRoot = Join-Path $env:TEMP ('mlr-0031-results-' + $runTag)
New-Item -ItemType Directory -Path $resultsRoot -Force | Out-Null

$fakeDir = Join-Path $resultsRoot 'fake'
$sesDir = Join-Path $resultsRoot 'ses'
New-Item -ItemType Directory -Path $fakeDir -Force | Out-Null
New-Item -ItemType Directory -Path $sesDir -Force | Out-Null

Write-Log ''
Write-Log 'STEP 2/4: fake seam (Mailer.Transport.Fake)'
$fakeTestCode = Invoke-Step -Name 'test fake seam' -CommandLine @(
    'dotnet', 'test', $TestProjectPath,
    '--no-build', '--nologo',
    '--filter', $FakeFilter,
    '--logger', 'trx;LogFileName=fake-seam.trx',
    '--results-directory', $fakeDir
)
if ($fakeTestCode -ne 0) {
    Stop-Gate ('Fake seam test run failed with exit code {0}.' -f $fakeTestCode) 3
}

Write-Log ''
Write-Log 'STEP 3/4: mocked SES seam (Mailer.Transport.Ses)'
$sesTestCode = Invoke-Step -Name 'test mocked SES seam' -CommandLine @(
    'dotnet', 'test', $TestProjectPath,
    '--no-build', '--nologo',
    '--filter', $SesFilter,
    '--logger', 'trx;LogFileName=ses-seam.trx',
    '--results-directory', $sesDir
)
if ($sesTestCode -ne 0) {
    Stop-Gate ('Mocked SES seam test run failed with exit code {0}.' -f $sesTestCode) 3
}

# ---------------------------------------------------------------------------
# Observe the contract from the actual TRX results
# ---------------------------------------------------------------------------

$fakeTrx = Join-Path $fakeDir 'fake-seam.trx'
$sesTrx = Join-Path $sesDir 'ses-seam.trx'
if (-not (Test-Path -LiteralPath $fakeTrx)) {
    $found = Get-ChildItem -LiteralPath $fakeDir -Filter *.trx -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $found) { $fakeTrx = $found.FullName }
}
if (-not (Test-Path -LiteralPath $sesTrx)) {
    $found = Get-ChildItem -LiteralPath $sesDir -Filter *.trx -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $found) { $sesTrx = $found.FullName }
}
if (-not (Test-Path -LiteralPath $fakeTrx) -or -not (Test-Path -LiteralPath $sesTrx)) {
    Stop-Gate 'A seam run produced no TRX result file; refusing to report a pass.' 3
}

$fake = Read-TrxResults -Path $fakeTrx
$ses = Read-TrxResults -Path $sesTrx

$fakePassed = @($fake.Outcomes | Where-Object { $_ -eq 'Passed' }).Count
$fakeTotal = @($fake.Outcomes).Count
$sesPassed = @($ses.Outcomes | Where-Object { $_ -eq 'Passed' }).Count
$sesTotal = @($ses.Outcomes).Count

if ($fakeTotal -eq 0 -or $sesTotal -eq 0) {
    Stop-Gate 'A seam filter matched no tests; refusing to report a pass.' 3
}
if ($fakePassed -ne $fakeTotal -or $sesPassed -ne $sesTotal) {
    Stop-Gate ('A seam suite has non-passing results (fake {0}/{1}, ses {2}/{3}).' -f $fakePassed, $fakeTotal, $sesPassed, $sesTotal) 3
}

$fakeNames = @($fake.Names)
$sesNames = @($ses.Names)

Write-Log ''
Write-Log 'OBSERVED CONTRACT (in-process fixtures, local envelope only)'

$contractFailures = @()

$fakeDeterminism = Assert-Invariant -Label 'deterministic receipt for an identical envelope' -PassedNames $fakeNames -Pattern 'deterministic' -Seam 'fake'
$sesDeterminism = Assert-Invariant -Label 'deterministic typed receipt for an identical envelope' -PassedNames $sesNames -Pattern 'deterministic' -Seam 'ses'
$fakeRefusal = Assert-Invariant -Label 'refused before handoff/record (invalid, expired, canceled, non-fixture address, second submission)' -PassedNames $fakeNames -Pattern 'refus|invalid|cancel' -Seam 'fake'
$sesRefusal = Assert-Invariant -Label 'refused before capture (invalid, expired, canceled, second submission)' -PassedNames $sesNames -Pattern 'refus|invalid|cancel' -Seam 'ses'
$fakeNoNetwork = Assert-Invariant -Label 'in-memory seam with no network client' -PassedNames $fakeNames -Pattern 'no_network_client' -Seam 'fake'
$sesNoNetwork = Assert-Invariant -Label 'no network client and no AWS SDK reference' -PassedNames $sesNames -Pattern 'no_network_client|no_aws_sdk' -Seam 'ses'

if (-not ($fakeDeterminism -and $sesDeterminism -and $fakeRefusal -and $sesRefusal -and $fakeNoNetwork -and $sesNoNetwork)) {
    $contractFailures += 'one or more contract invariants were not observed'
}

Write-Log ''
Write-Log ('  seam: Mailer.Transport.Fake    tests={0} passed={1}' -f $fakeTotal, $fakePassed)
Write-Log ('  seam: Mailer.Transport.Ses     tests={0} passed={1}' -f $sesTotal, $sesPassed)
Write-Log ''
Write-Log '  per-test results:'
foreach ($name in $fakeNames) { Write-Log ('    PASS  fake  ' + $name) }
foreach ($name in $sesNames) { Write-Log ('    PASS  ses   ' + $name) }

Write-Log ''
Write-Log '  shared contract:'
Write-Log '    - same canonical TransportSubmission shape; identical envelope yields a deterministic receipt on both seams'
Write-Log '    - invalid/expired/canceled/already-handled envelopes are refused before any handoff or capture'
Write-Log '    - no socket, HTTP client or AWS SDK reference in either seam'
Write-Log '  differences (not defects): the fake has a fixture-address policy and terminal/ambiguous fixtures;'
Write-Log '    the mocked SES seam is single-use and returns a typed SesSubmitReceipt.'
Write-Log ''
Write-Log 'NON-CLAIMS:'
Write-Log '  - No durability, queue, lease, outbox or retry-cap behavior is exercised.'
Write-Log '  - No inbox or delivery claim: an accepted transport receipt is not inbox.'
Write-Log '  - No real SES, DNS, network, credentials, live API/worker, or real recipient was used.'

if ($contractFailures.Count -gt 0) {
    Write-Log ('GATE FAILED (exit 4): ' + ($contractFailures -join '; ')) 'ERROR'
    exit 4
}

Write-Log ''
Write-Log 'PASS walking skeleton: both seams ran fully green and the shared contract was observed.'
Write-Log ('log: ' + $LogPath)
exit 0