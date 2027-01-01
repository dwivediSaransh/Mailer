<#
.SYNOPSIS
    Fail-closed local build and test preflight verifier for the Mailer Angular portal (MLR-0325).

.DESCRIPTION
    Resolves apps/mailer relative to the Mailer repository root, validates the
    package-lock.json lockfile and installed node_modules, enforces the
    engines.node SemVer range from apps/mailer/package.json before launching
    Angular, runs the locked portal build and unit test suite with a machine-
    readable JSON test report, and fails closed unless fresh build artifacts and
    fresh passing test results (with zero failures, zero skipped/pending/todo
    tests, and >0 executed tests) are produced.

    This script never modifies application source, lockfiles, hosted CI,
    release settings, or the machine-wide Node.js default. Passing -NodePath
    prepends that binary's directory to PATH only for the lifetime of this
    process.

.PARAMETER RepoRoot
    Path to the Mailer repository root. Defaults to three levels above this
    script (services/mailer/scripts -> repo root).

.PARAMETER NodePath
    Optional path to a specific node executable (for example, a supported
    Node.js binary outside the default PATH). Does not alter machine-wide PATH.

.PARAMETER TestResultPath
    Path where the machine-readable Vitest JSON report is written and read.
    Defaults to a timestamped file under %TEMP%.

.PARAMETER LogPath
    Log file to append the verification transcript to. Defaults to a
    timestamped file under %TEMP%.

.PARAMETER BuildCommand
    Optional command array override for the build step. Defaults to
    @('npm', 'run', 'build').

.PARAMETER TestCommand
    Optional command array override for the test step. Defaults to
    @('npm', 'test', '--', '--reporters=json', "--output-file=$TestResultPath").

.EXAMPLE
    .\services\mailer\scripts\verify-portal.ps1

.EXAMPLE
    .\services\mailer\scripts\verify-portal.ps1 -NodePath "C:\path\to\node.exe"

.NOTES
    Exit codes:
      0 = Node range, locked build artifacts, and machine-readable test results verified
      1 = Preflight, configuration, lockfile, or engines.node range failure
      2 = Build failed or fresh build artifacts missing
      3 = Test failed, missing/stale/malformed JSON results, or zero/skipped tests
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$NodePath = '',
    [string]$TestResultPath = '',
    [string]$LogPath = '',
    [string[]]$BuildCommand = @(),
    [string[]]$TestCommand = @()
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))
}
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-portal-verify-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
if ([string]::IsNullOrWhiteSpace($TestResultPath)) {
    $TestResultPath = Join-Path $env:TEMP ('mailer-portal-test-results-{0}.json' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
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
    Write-Log ('PORTAL PREFLIGHT FAILED (exit {0})' -f $ExitCode) 'ERROR'
    exit $ExitCode
}

function ConvertFrom-SemVer {
    param([string]$VersionText)
    $trimmed = $VersionText.Trim()
    if ($trimmed -notmatch '^v?(?<maj>\d+)(?:\.(?<min>\d+))?(?:\.(?<pat>\d+))?(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+.*)?$') {
        return $null
    }
    $hasMin = $null -ne $Matches['min'] -and $Matches['min'] -ne ''
    $hasPat = $null -ne $Matches['pat'] -and $Matches['pat'] -ne ''
    return [pscustomobject]@{
        Major      = [int]$Matches['maj']
        Minor      = if ($hasMin) { [int]$Matches['min'] } else { 0 }
        Patch      = if ($hasPat) { [int]$Matches['pat'] } else { 0 }
        HasMinor   = $hasMin
        HasPatch   = $hasPat
        Prerelease = $Matches['pre']
    }
}

function Compare-SemVerTuple {
    param($Left, $Right)
    foreach ($field in @('Major', 'Minor', 'Patch')) {
        if ($Left.$field -lt $Right.$field) { return -1 }
        if ($Left.$field -gt $Right.$field) { return 1 }
    }
    return 0
}

function Test-SemVerComparator {
    param($Actual, [string]$Comparator)
    $c = $Comparator.Trim()
    if ([string]::IsNullOrWhiteSpace($c) -or $c -eq '*') {
        return $true
    }
    if ($c -match '^(?<op>\^|~|>=|<=|>|<|=)?(?<ver>.+)$') {
        $op = if ($Matches['op']) { $Matches['op'] } else { '=' }
        $target = ConvertFrom-SemVer $Matches['ver']
        if ($null -eq $target) {
            throw "Unsupported SemVer comparator: '$Comparator'"
        }
        $cmp = Compare-SemVerTuple $Actual $target
        switch ($op) {
            '>=' { return $cmp -ge 0 }
            '<=' { return $cmp -le 0 }
            '>'  { return $cmp -gt 0 }
            '<'  { return $cmp -lt 0 }
            '='  { return $cmp -eq 0 }
            '^'  {
                if ($cmp -lt 0) { return $false }
                if ($target.Major -gt 0) {
                    $upper = [pscustomobject]@{ Major = $target.Major + 1; Minor = 0; Patch = 0 }
                } elseif ($target.HasMinor -and $target.Minor -gt 0) {
                    $upper = [pscustomobject]@{ Major = 0; Minor = $target.Minor + 1; Patch = 0 }
                } elseif ($target.HasPatch) {
                    $upper = [pscustomobject]@{ Major = 0; Minor = 0; Patch = $target.Patch + 1 }
                } else {
                    $upper = [pscustomobject]@{ Major = 1; Minor = 0; Patch = 0 }
                }
                return (Compare-SemVerTuple $Actual $upper) -lt 0
            }
            '~'  {
                if ($cmp -lt 0) { return $false }
                if ($target.HasMinor) {
                    $upper = [pscustomobject]@{ Major = $target.Major; Minor = $target.Minor + 1; Patch = 0 }
                } else {
                    $upper = [pscustomobject]@{ Major = $target.Major + 1; Minor = 0; Patch = 0 }
                }
                return (Compare-SemVerTuple $Actual $upper) -lt 0
            }
        }
    }
    throw "Unrecognized SemVer comparator: '$Comparator'"
}

function Test-SemVerRange {
    param([string]$VersionText, [string]$RangeText)
    $actual = ConvertFrom-SemVer $VersionText
    if ($null -eq $actual -or -not $actual.HasMinor -or -not $actual.HasPatch) {
        return $false
    }
    if (-not [string]::IsNullOrWhiteSpace($actual.Prerelease)) {
        return $false
    }
    $branches = $RangeText -split '\|\|'
    foreach ($branch in $branches) {
        $tokens = @($branch.Trim() -split '\s+' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        if ($tokens.Count -eq 0) { continue }
        $allMatch = $true
        foreach ($token in $tokens) {
            if (-not (Test-SemVerComparator -Actual $actual -Comparator $token)) {
                $allMatch = $false
                break
            }
        }
        if ($allMatch) {
            return $true
        }
    }
    return $false
}

function Invoke-PortalCommand {
    param(
        [string]$StepName,
        [string[]]$CommandLine,
        [string]$WorkingDirectory
    )
    Write-Log ''
    Write-Log ("== {0} ==" -f $StepName)
    Write-Log ('COMMAND: ' + ($CommandLine -join ' '))
    $exe = $CommandLine[0]
    $argsList = if ($CommandLine.Length -gt 1) { @($CommandLine[1..($CommandLine.Length - 1)]) } else { @() }

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    Push-Location $WorkingDirectory
    try {
        $output = & $exe @argsList 2>&1
        $exitCode = $LASTEXITCODE
    } finally {
        Pop-Location
        $ErrorActionPreference = $prevEap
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

$originalPath = $env:PATH
try {
    Write-Log 'MLR-0325 Mailer Angular portal fail-closed preflight'
    Write-Log ('repo root: ' + $RepoRoot)
    Write-Log ('log: ' + $LogPath)

    $portalRoot = Join-Path $RepoRoot 'apps/mailer'
    if (-not (Test-Path -LiteralPath $portalRoot -PathType Container)) {
        Stop-Gate ('Portal directory not found at ' + $portalRoot) 1
    }

    $packageJsonPath = Join-Path $portalRoot 'package.json'
    $lockfilePath = Join-Path $portalRoot 'package-lock.json'
    $angularJsonPath = Join-Path $portalRoot 'angular.json'
    $nodeModulesPath = Join-Path $portalRoot 'node_modules'
    $installedLockPath = Join-Path $nodeModulesPath '.package-lock.json'

    foreach ($requiredFile in @($packageJsonPath, $lockfilePath, $angularJsonPath)) {
        if (-not (Test-Path -LiteralPath $requiredFile -PathType Leaf)) {
            Stop-Gate ('Required portal file missing: ' + $requiredFile) 1
        }
    }
    if (-not (Test-Path -LiteralPath $nodeModulesPath -PathType Container) -or -not (Test-Path -LiteralPath $installedLockPath -PathType Leaf)) {
        Stop-Gate ('Locked node_modules missing or incomplete at ' + $nodeModulesPath + '. Run locked install (npm ci) with a supported Node binary first.') 1
    }

    $packageJson = Get-Content -LiteralPath $packageJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $enginesNode = [string]$packageJson.engines.node
    if ([string]::IsNullOrWhiteSpace($enginesNode)) {
        Stop-Gate 'package.json does not declare engines.node.' 1
    }
    if ([string]::IsNullOrWhiteSpace([string]$packageJson.scripts.build) -or [string]::IsNullOrWhiteSpace([string]$packageJson.scripts.test)) {
        Stop-Gate 'package.json must declare both scripts.build and scripts.test.' 1
    }

    if (-not [string]::IsNullOrWhiteSpace($NodePath)) {
        if (-not (Test-Path -LiteralPath $NodePath -PathType Leaf)) {
            Stop-Gate ('Specified -NodePath does not exist: ' + $NodePath) 1
        }
        $nodeBinDir = Split-Path -Parent (Resolve-Path -LiteralPath $NodePath).Path
        $env:PATH = $nodeBinDir + [IO.Path]::PathSeparator + $originalPath
        $resolvedNodeExe = (Resolve-Path -LiteralPath $NodePath).Path
    } else {
        $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
        if ($null -eq $nodeCmd) {
            Stop-Gate 'node executable not found in PATH.' 1
        }
        $resolvedNodeExe = $nodeCmd.Source
    }

    $nodeVersionRaw = (& $resolvedNodeExe -v 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($nodeVersionRaw)) {
        Stop-Gate ('Failed to query Node version from ' + $resolvedNodeExe) 1
    }
    Write-Log ('node binary: ' + $resolvedNodeExe)
    Write-Log ('node version: ' + $nodeVersionRaw)
    Write-Log ('engines.node: ' + $enginesNode)

    if (-not (Test-SemVerRange -VersionText $nodeVersionRaw -RangeText $enginesNode)) {
        Stop-Gate ('Node version {0} does not satisfy engines.node "{1}". Aborting before launching Angular.' -f $nodeVersionRaw, $enginesNode) 1
    }

    $npmCmd = Get-Command npm -ErrorAction SilentlyContinue
    if ($null -eq $npmCmd) {
        Stop-Gate 'npm CLI not found alongside selected Node binary.' 1
    }

    $angularJson = Get-Content -LiteralPath $angularJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $outputPathRel = [string]$angularJson.projects.'mailer-portal'.architect.build.options.outputPath
    if ([string]::IsNullOrWhiteSpace($outputPathRel)) {
        $outputPathRel = 'dist/mailer-portal'
    }
    $distPath = Join-Path $portalRoot $outputPathRel

    if ($BuildCommand.Count -eq 0) {
        $BuildCommand = @('npm', 'run', 'build')
    }
    if ($TestCommand.Count -eq 0) {
        $TestCommand = @('npm', 'test', '--', '--reporters=json', "--output-file=$TestResultPath")
    }

    # Clear prior build output so stale artifacts cannot satisfy the freshness check.
    if (Test-Path -LiteralPath $distPath) {
        Remove-Item -LiteralPath $distPath -Recurse -Force
    }
    $buildStartUtc = [DateTime]::UtcNow.AddSeconds(-1)

    $buildExit = Invoke-PortalCommand -StepName 'STEP 1/2: locked portal build' -CommandLine $BuildCommand -WorkingDirectory $portalRoot
    if ($buildExit -ne 0) {
        Stop-Gate ('Portal build failed with exit code {0}.' -f $buildExit) 2
    }

    if (-not (Test-Path -LiteralPath $distPath -PathType Container)) {
        Stop-Gate ('Portal build exited 0 but output directory is missing: ' + $distPath) 2
    }
    $freshArtifacts = @(Get-ChildItem -LiteralPath $distPath -Recurse -File | Where-Object {
        $_.Length -gt 0 -and $_.LastWriteTimeUtc -ge $buildStartUtc
    })
    $freshIndex = @($freshArtifacts | Where-Object { $_.Name -eq 'index.html' })
    $freshJs = @($freshArtifacts | Where-Object { $_.Extension -eq '.js' })
    if ($freshIndex.Count -eq 0 -or $freshJs.Count -eq 0) {
        Stop-Gate ('Portal build exited 0 but did not produce fresh index.html and .js bundle artifacts under ' + $distPath) 2
    }
    $totalBytes = ($freshArtifacts | Measure-Object -Property Length -Sum).Sum
    Write-Log ('build artifacts verified: {0} fresh file(s), {1} bytes under {2}' -f $freshArtifacts.Count, $totalBytes, $distPath)

    # Clear prior test report so stale results cannot satisfy the freshness check.
    if (Test-Path -LiteralPath $TestResultPath) {
        Remove-Item -LiteralPath $TestResultPath -Force
    }
    $testStartUtc = [DateTime]::UtcNow.AddSeconds(-1)

    $testExit = Invoke-PortalCommand -StepName 'STEP 2/2: locked portal unit tests' -CommandLine $TestCommand -WorkingDirectory $portalRoot
    if ($testExit -ne 0) {
        Stop-Gate ('Portal unit tests failed with exit code {0}.' -f $testExit) 3
    }

    if (-not (Test-Path -LiteralPath $TestResultPath -PathType Leaf)) {
        Stop-Gate ('Test command exited 0 but emitted no machine-readable result file at ' + $TestResultPath) 3
    }
    $reportFile = Get-Item -LiteralPath $TestResultPath
    if ($reportFile.Length -le 0 -or $reportFile.LastWriteTimeUtc -lt $testStartUtc) {
        Stop-Gate ('Test result file is empty or stale: ' + $TestResultPath) 3
    }

    try {
        $report = Get-Content -LiteralPath $TestResultPath -Raw -Encoding UTF8 | ConvertFrom-Json
    } catch {
        Stop-Gate ('Test result file is not valid JSON: ' + $_.Exception.Message) 3
    }

    if ($null -eq $report.numTotalTests -or $null -eq $report.numPassedTests -or $null -eq $report.numFailedTests) {
        Stop-Gate 'Test result JSON is missing required test count fields.' 3
    }

    $totalTests = [int]$report.numTotalTests
    $passedTests = [int]$report.numPassedTests
    $failedTests = [int]$report.numFailedTests
    $pendingTests = if ($null -ne $report.numPendingTests) { [int]$report.numPendingTests } else { 0 }
    $todoTests = if ($null -ne $report.numTodoTests) { [int]$report.numTodoTests } else { 0 }
    $totalSuites = if ($null -ne $report.numTotalTestSuites) { [int]$report.numTotalTestSuites } else { 0 }
    $passedSuites = if ($null -ne $report.numPassedTestSuites) { [int]$report.numPassedTestSuites } else { 0 }
    $failedSuites = if ($null -ne $report.numFailedTestSuites) { [int]$report.numFailedTestSuites } else { 0 }
    $pendingSuites = if ($null -ne $report.numPendingTestSuites) { [int]$report.numPendingTestSuites } else { 0 }

    if ($null -ne $report.success -and -not [bool]$report.success) {
        Stop-Gate 'Test result JSON reported success=false.' 3
    }
    if ($totalTests -le 0 -or $passedTests -le 0) {
        Stop-Gate ('Zero-test run rejected: total={0}, passed={1}.' -f $totalTests, $passedTests) 3
    }
    if ($failedTests -ne 0 -or $failedSuites -ne 0) {
        Stop-Gate ('Test failures detected: failedTests={0}, failedSuites={1}.' -f $failedTests, $failedSuites) 3
    }
    if ($pendingTests -ne 0 -or $todoTests -ne 0 -or $pendingSuites -ne 0) {
        Stop-Gate ('Skipped or todo tests are not allowed: pendingTests={0}, todoTests={1}, pendingSuites={2}.' -f $pendingTests, $todoTests, $pendingSuites) 3
    }
    if ($passedTests -ne $totalTests) {
        Stop-Gate ('Passed test count ({0}) does not equal total test count ({1}).' -f $passedTests, $totalTests) 3
    }

    $suiteResults = @($report.testResults)
    if ($suiteResults.Count -eq 0) {
        Stop-Gate 'Test result JSON contains no testResults suite entries.' 3
    }
    foreach ($suite in $suiteResults) {
        if ([string]$suite.status -ne 'passed') {
            Stop-Gate ('Test suite did not pass ({0}): {1}' -f $suite.status, $suite.name) 3
        }
        foreach ($assertion in @($suite.assertionResults)) {
            if ([string]$assertion.status -ne 'passed') {
                Stop-Gate ('Test assertion did not pass ({0}): {1}' -f $assertion.status, $assertion.fullName) 3
            }
        }
    }

    Write-Log ('test results verified: suites {0}/{1} passed, tests {2}/{3} passed, failed={4}, skipped={5}, todo={6}' -f $passedSuites, $totalSuites, $passedTests, $totalTests, $failedTests, $pendingTests, $todoTests)
    Write-Log ('test report: ' + $TestResultPath)
    Write-Log 'PORTAL PREFLIGHT PASSED'
    exit 0
} finally {
    $env:PATH = $originalPath
}
