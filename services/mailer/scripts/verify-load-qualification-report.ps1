<#
.SYNOPSIS
    Offline validator for a local-load.ps1 JSON result and original process exit code (MLR-0327).

.DESCRIPTION
    Validates a JSON report produced by services/mailer/scripts/local-load.ps1 together with
    the original process exit code against the Mailer local load acceptance criteria:
      - Original process exit code is 0.
      - Sustained phase: 1800 seconds at 10 req/s (18000 offered), all sent and accepted,
        p95 <= 300 ms, zero misses, zero interruptions, zero failures, Passed = true.
      - Burst phase: 10 seconds at 50 req/s (500 offered), all sent and accepted,
        p95 <= 300 ms, zero misses, zero interruptions, zero failures, Passed = true.
      - Warmup count equals 3, and all four persistence counters (messages, recipients,
        outbox, reservations) equal accepted + 3 warmups (18503), with persisted = true
        and passed = true.
      - Checks elapsed time against the last offered slot, sender concurrency against the
        generator's 32-request capacity, scheduling-gap plausibility, and the exact
        reported Sent/Seconds rate.
      - Rejects missing, malformed, and internally inconsistent reports.

    IMPORTANT: Valid metrics alone cannot qualify a host or artifact. Sample reports are
    never release evidence, and passing this offline validator does not by itself qualify
    any host, build, or release artifact.

.PARAMETER ReportPath
    Path to the JSON output file produced by local-load.ps1.

.PARAMETER ExitCode
    Original process exit code returned by local-load.ps1.

.EXAMPLE
    .\scripts\verify-load-qualification-report.ps1 -ReportPath .\load-report.json -ExitCode 0

.NOTES
    Exit codes:
      0  Report and exit code satisfy all Mailer local load qualification criteria.
      1  Qualification criteria failed or report data is inconsistent.
      2  Missing, unreadable, or malformed input or invalid arguments.

    Tested with Windows PowerShell 5.1.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$ReportPath = '',

    [Parameter(Position = 1)]
    [Nullable[int]]$ExitCode = $null
)

$ErrorActionPreference = 'Stop'

function Write-FailureMessage {
    param([string]$Message)
    [Console]::Error.WriteLine($Message)
}

function Try-GetExactInt64 {
    param(
        [object]$Value,
        [ref]$Result
    )

    if ($null -eq $Value -or $Value -is [bool] -or $Value -is [string]) {
        return $false
    }

    if ($Value -is [int] -or $Value -is [long] -or $Value -is [int16] -or $Value -is [byte] -or $Value -is [sbyte] -or $Value -is [uint16] -or $Value -is [uint32]) {
        $Result.Value = [long]$Value
        return $true
    }

    if ($Value -is [decimal]) {
        if ([decimal]::Truncate($Value) -ne $Value) {
            return $false
        }
        if ($Value -lt [decimal][long]::MinValue -or $Value -gt [decimal][long]::MaxValue) {
            return $false
        }
        $Result.Value = [long]$Value
        return $true
    }

    if ($Value -is [double]) {
        if ([double]::IsNaN($Value) -or [double]::IsInfinity($Value)) {
            return $false
        }
        if ([Math]::Truncate($Value) -ne $Value) {
            return $false
        }
        if ($Value -lt [double][long]::MinValue -or $Value -gt [double][long]::MaxValue) {
            return $false
        }
        $Result.Value = [long]$Value
        return $true
    }

    return $false
}

function Try-GetFiniteDouble {
    param(
        [object]$Value,
        [ref]$Result
    )

    if ($null -eq $Value -or $Value -is [bool] -or $Value -is [string]) {
        return $false
    }

    if ($Value -is [int] -or $Value -is [long] -or $Value -is [double] -or $Value -is [float] -or $Value -is [decimal] -or $Value -is [int16] -or $Value -is [byte] -or $Value -is [sbyte] -or $Value -is [uint16] -or $Value -is [uint32]) {
        $parsed = [double]$Value
        if ([double]::IsNaN($parsed) -or [double]::IsInfinity($parsed)) {
            return $false
        }
        $Result.Value = $parsed
        return $true
    }

    return $false
}

function Get-ObjectProperty {
    param(
        [PSCustomObject]$Object,
        [string]$Name
    )

    return $Object.PSObject.Properties | Where-Object { $_.Name -ceq $Name } | Select-Object -First 1
}

function Validate-Phase {
    param(
        [object]$Phase,
        [string]$ExpectedName,
        [long]$ExpectedSeconds,
        [long]$ExpectedRate,
        [System.Collections.Generic.List[string]]$ValidationErrors,
        [System.Collections.Generic.List[string]]$MalformedErrors,
        [ref]$AcceptedOut
    )

    $AcceptedOut.Value = 0

    if ($null -eq $Phase -or $Phase -isnot [PSCustomObject]) {
        $ValidationErrors.Add("Phase '$ExpectedName' is missing or not a JSON object.")
        return
    }

    $requiredProps = @(
        'Name', 'Seconds', 'TargetPerSecond', 'Offered', 'Sent', 'Accepted',
        'Missed', 'SchedulerMisses', 'SenderCapacityMisses', 'InterruptedSlots',
        'PeakInFlight', 'UnattemptedAfterStop', 'StopReason', 'ObservedPerSecond',
        'ElapsedSeconds', 'P95Milliseconds', 'LongestSchedulingGapMilliseconds',
        'Interrupted', 'Failures', 'Passed'
    )

    foreach ($propName in $requiredProps) {
        if ($null -eq (Get-ObjectProperty -Object $Phase -Name $propName)) {
            $MalformedErrors.Add("Phase '$ExpectedName' is missing required property '$propName'.")
        }
    }

    if ($MalformedErrors.Count -gt 0) {
        return
    }

    $nameVal = (Get-ObjectProperty -Object $Phase -Name 'Name').Value
    if ($nameVal -isnot [string] -or $nameVal -cne $ExpectedName) {
        $ValidationErrors.Add("Phase '$ExpectedName' Name must be '$ExpectedName', got '$nameVal'.")
    }

    [long]$seconds = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'Seconds').Value -Result ([ref]$seconds))) {
        $MalformedErrors.Add("Phase '$ExpectedName' Seconds must be an integer.")
    } elseif ($seconds -ne $ExpectedSeconds) {
        $ValidationErrors.Add("Phase '$ExpectedName' Seconds must be $ExpectedSeconds, got $seconds.")
    }

    [long]$rate = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'TargetPerSecond').Value -Result ([ref]$rate))) {
        $MalformedErrors.Add("Phase '$ExpectedName' TargetPerSecond must be an integer.")
    } elseif ($rate -ne $ExpectedRate) {
        $ValidationErrors.Add("Phase '$ExpectedName' TargetPerSecond must be $ExpectedRate, got $rate.")
    }

    $expectedOffered = $ExpectedSeconds * $ExpectedRate
    # local-load.ps1 measures a fixed slot schedule, slot 0 through Offered - 1,
    # and drains all submitted requests before reading the phase stopwatch.
    # For a fully accepted phase, the last slot cannot have been sent early.
    $slotIntervalMilliseconds = 1000.0 / [double]$ExpectedRate
    $lastSlotMilliseconds = ($expectedOffered - 1) * $slotIntervalMilliseconds
    $minimumElapsedSeconds = $lastSlotMilliseconds / 1000.0
    $maximumElapsedSeconds = $ExpectedSeconds + 35
    # The generator accounts for each slot gap (including time to the first slot).
    # The largest of Offered gaps cannot be less than their minimum possible average.
    $minimumSchedulingGapMilliseconds = $lastSlotMilliseconds / [double]$expectedOffered
    # Zero scheduler misses also prove each elapsed slot time e_i is in
    # [i*interval, (i+1)*interval). Consecutive gaps must be strictly less
    # than 2*interval (the first is less than one interval). The generator
    # reports the unrounded maximum gap, so equality is not a passing case.
    $exclusiveMaximumSchedulingGapMilliseconds = 2 * $slotIntervalMilliseconds
    $maximumInFlight = 32 # MeasurePhaseAsync's maxInFlight in local-load.ps1
    [long]$offered = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'Offered').Value -Result ([ref]$offered))) {
        $MalformedErrors.Add("Phase '$ExpectedName' Offered must be an integer.")
    } elseif ($offered -ne $expectedOffered) {
        $ValidationErrors.Add("Phase '$ExpectedName' Offered must be $expectedOffered, got $offered.")
    }

    [long]$sent = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'Sent').Value -Result ([ref]$sent))) {
        $MalformedErrors.Add("Phase '$ExpectedName' Sent must be an integer.")
    } elseif ($sent -ne $expectedOffered) {
        $ValidationErrors.Add("Phase '$ExpectedName' Sent must equal Offered ($expectedOffered), got $sent.")
    }

    [long]$accepted = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'Accepted').Value -Result ([ref]$accepted))) {
        $MalformedErrors.Add("Phase '$ExpectedName' Accepted must be an integer.")
    } else {
        $AcceptedOut.Value = $accepted
        if ($accepted -ne $expectedOffered) {
            $ValidationErrors.Add("Phase '$ExpectedName' Accepted must equal Offered ($expectedOffered), got $accepted.")
        }
    }

    foreach ($zeroField in @('Missed', 'SchedulerMisses', 'SenderCapacityMisses', 'InterruptedSlots', 'UnattemptedAfterStop')) {
        [long]$val = 0
        if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name $zeroField).Value -Result ([ref]$val))) {
            $MalformedErrors.Add("Phase '$ExpectedName' $zeroField must be an integer.")
        } elseif ($val -ne 0) {
            $ValidationErrors.Add("Phase '$ExpectedName' $zeroField must be 0, got $val.")
        }
    }

    [long]$peakInFlight = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $Phase -Name 'PeakInFlight').Value -Result ([ref]$peakInFlight))) {
        $MalformedErrors.Add("Phase '$ExpectedName' PeakInFlight must be an integer.")
    } elseif ($peakInFlight -lt 1 -or $peakInFlight -gt [Math]::Min([long]$maximumInFlight, [Math]::Min($sent, $expectedOffered))) {
        $ValidationErrors.Add("Phase '$ExpectedName' PeakInFlight must be positive and at most $maximumInFlight and Sent, got $peakInFlight.")
    }

    $stopReason = (Get-ObjectProperty -Object $Phase -Name 'StopReason').Value
    if ($null -ne $stopReason) {
        $ValidationErrors.Add("Phase '$ExpectedName' StopReason must be null, got '$stopReason'.")
    }

    $interrupted = (Get-ObjectProperty -Object $Phase -Name 'Interrupted').Value
    if ($interrupted -isnot [bool]) {
        $MalformedErrors.Add("Phase '$ExpectedName' Interrupted must be a boolean.")
    } elseif ($interrupted) {
        $ValidationErrors.Add("Phase '$ExpectedName' Interrupted must be false.")
    }

    $phasePassed = (Get-ObjectProperty -Object $Phase -Name 'Passed').Value
    if ($phasePassed -isnot [bool]) {
        $MalformedErrors.Add("Phase '$ExpectedName' Passed must be a boolean.")
    } elseif (-not $phasePassed) {
        $ValidationErrors.Add("Phase '$ExpectedName' Passed must be true.")
    }

    [double]$p95 = 0
    $p95Raw = (Get-ObjectProperty -Object $Phase -Name 'P95Milliseconds').Value
    if ($null -eq $p95Raw) {
        $ValidationErrors.Add("Phase '$ExpectedName' P95Milliseconds must not be null.")
    } elseif (-not (Try-GetFiniteDouble -Value $p95Raw -Result ([ref]$p95))) {
        $MalformedErrors.Add("Phase '$ExpectedName' P95Milliseconds must be a finite number.")
    } elseif ($p95 -lt 0 -or $p95 -gt 300.0) {
        $ValidationErrors.Add("Phase '$ExpectedName' P95Milliseconds must be in [0, 300], got $p95.")
    }

    [double]$maxGap = 0
    if (-not (Try-GetFiniteDouble -Value (Get-ObjectProperty -Object $Phase -Name 'LongestSchedulingGapMilliseconds').Value -Result ([ref]$maxGap))) {
        $MalformedErrors.Add("Phase '$ExpectedName' LongestSchedulingGapMilliseconds must be a finite number.")
    } elseif ($maxGap -lt $minimumSchedulingGapMilliseconds -or $maxGap -ge $exclusiveMaximumSchedulingGapMilliseconds -or $maxGap -gt 5000.0) {
        $ValidationErrors.Add("Phase '$ExpectedName' LongestSchedulingGapMilliseconds must be in [$minimumSchedulingGapMilliseconds, $exclusiveMaximumSchedulingGapMilliseconds) and at most 5000, got $maxGap.")
    }

    [double]$elapsed = 0
    if (-not (Try-GetFiniteDouble -Value (Get-ObjectProperty -Object $Phase -Name 'ElapsedSeconds').Value -Result ([ref]$elapsed))) {
        $MalformedErrors.Add("Phase '$ExpectedName' ElapsedSeconds must be a finite number.")
    } elseif ($elapsed -lt $minimumElapsedSeconds -or $elapsed -gt $maximumElapsedSeconds) {
        $ValidationErrors.Add("Phase '$ExpectedName' ElapsedSeconds must be in [$minimumElapsedSeconds, $maximumElapsedSeconds], got $elapsed.")
    }

    [double]$observedRate = 0
    if (-not (Try-GetFiniteDouble -Value (Get-ObjectProperty -Object $Phase -Name 'ObservedPerSecond').Value -Result ([ref]$observedRate))) {
        $MalformedErrors.Add("Phase '$ExpectedName' ObservedPerSecond must be a finite number.")
    } elseif ($seconds -gt 0) {
        $expectedObserved = [Math]::Round($sent / [double]$seconds, 2)
        # The generator emits exactly Math.Round(Sent / Seconds, 2); do not
        # accept an arbitrary tolerance as if it were the reported value.
        if ($observedRate -ne $expectedObserved) {
            $ValidationErrors.Add("Phase '$ExpectedName' ObservedPerSecond ($observedRate) is inconsistent with Sent/Seconds ($expectedObserved).")
        }
    }

    $failures = (Get-ObjectProperty -Object $Phase -Name 'Failures').Value
    if ($null -eq $failures -or $failures -isnot [PSCustomObject]) {
        $MalformedErrors.Add("Phase '$ExpectedName' Failures must be a JSON object.")
    } else {
        $failureProps = @($failures.PSObject.Properties)
        if ($failureProps.Count -gt 0) {
            $ValidationErrors.Add("Phase '$ExpectedName' Failures must be empty, found $($failureProps.Count) status bucket(s).")
        }
    }
}

if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    Write-FailureMessage 'ReportPath is required (-ReportPath).'
    exit 2
}

if ($null -eq $ExitCode) {
    Write-FailureMessage 'Original process exit code is required (-ExitCode).'
    exit 2
}

if (-not (Test-Path -LiteralPath $ReportPath -PathType Leaf)) {
    Write-FailureMessage "Load report file not found: $ReportPath"
    exit 2
}

try {
    $rawJson = Get-Content -LiteralPath $ReportPath -Raw -Encoding UTF8
} catch {
    Write-FailureMessage "Failed to read load report file '$ReportPath': $($_.Exception.Message)"
    exit 2
}

if ([string]::IsNullOrWhiteSpace($rawJson)) {
    Write-FailureMessage "Load report file '$ReportPath' is empty."
    exit 2
}

try {
    $report = $rawJson | ConvertFrom-Json
} catch {
    Write-FailureMessage "Load report file '$ReportPath' is not valid JSON: $($_.Exception.Message)"
    exit 2
}

if ($null -eq $report -or $report -isnot [PSCustomObject]) {
    Write-FailureMessage "Load report root must be a JSON object."
    exit 2
}

$malformedErrors = New-Object 'System.Collections.Generic.List[string]'
$validationErrors = New-Object 'System.Collections.Generic.List[string]'

$requiredTopLevel = @(
    'sustained', 'burst', 'warmup', 'messages', 'recipients',
    'outbox', 'reservations', 'persisted', 'passed'
)

foreach ($propName in $requiredTopLevel) {
    if ($null -eq (Get-ObjectProperty -Object $report -Name $propName)) {
        $malformedErrors.Add("Report is missing required top-level property '$propName'.")
    }
}

if ($ExitCode -ne 0) {
    $validationErrors.Add("Original local-load.ps1 process exit code must be 0, got $ExitCode.")
}

if ($malformedErrors.Count -eq 0) {
    [long]$sustainedAccepted = 0
    [long]$burstAccepted = 0

    Validate-Phase -Phase (Get-ObjectProperty -Object $report -Name 'sustained').Value `
        -ExpectedName 'sustained' -ExpectedSeconds 1800 -ExpectedRate 10 `
        -ValidationErrors $validationErrors -MalformedErrors $malformedErrors -AcceptedOut ([ref]$sustainedAccepted)

    Validate-Phase -Phase (Get-ObjectProperty -Object $report -Name 'burst').Value `
        -ExpectedName 'burst' -ExpectedSeconds 10 -ExpectedRate 50 `
        -ValidationErrors $validationErrors -MalformedErrors $malformedErrors -AcceptedOut ([ref]$burstAccepted)

    [long]$warmup = 0
    if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $report -Name 'warmup').Value -Result ([ref]$warmup))) {
        $malformedErrors.Add("Report 'warmup' must be an integer.")
    } elseif ($warmup -ne 3) {
        $validationErrors.Add("Report 'warmup' must be 3, got $warmup.")
    }

    $expectedPersistedTotal = 3 + 18000 + 500
    $actualAcceptedPlusWarmup = $warmup + $sustainedAccepted + $burstAccepted
    if ($actualAcceptedPlusWarmup -ne $expectedPersistedTotal) {
        $validationErrors.Add("Total accepted + warmup must equal $expectedPersistedTotal, got $actualAcceptedPlusWarmup.")
    }

    foreach ($counterName in @('messages', 'recipients', 'outbox', 'reservations')) {
        [long]$counterVal = 0
        if (-not (Try-GetExactInt64 -Value (Get-ObjectProperty -Object $report -Name $counterName).Value -Result ([ref]$counterVal))) {
            $malformedErrors.Add("Report '$counterName' must be an integer.")
        } elseif ($counterVal -ne $expectedPersistedTotal -or $counterVal -ne $actualAcceptedPlusWarmup) {
            $validationErrors.Add("Persistence counter '$counterName' ($counterVal) must equal accepted + 3 warmups ($expectedPersistedTotal).")
        }
    }

    $persistedFlag = (Get-ObjectProperty -Object $report -Name 'persisted').Value
    if ($persistedFlag -isnot [bool]) {
        $malformedErrors.Add("Report 'persisted' must be a boolean.")
    } elseif (-not $persistedFlag) {
        $validationErrors.Add("Report 'persisted' must be true.")
    }

    $passedFlag = (Get-ObjectProperty -Object $report -Name 'passed').Value
    if ($passedFlag -isnot [bool]) {
        $malformedErrors.Add("Report 'passed' must be a boolean.")
    } elseif (-not $passedFlag) {
        $validationErrors.Add("Report 'passed' must be true.")
    }
}

if ($malformedErrors.Count -gt 0) {
    foreach ($err in $malformedErrors) {
        Write-FailureMessage "MALFORMED: $err"
    }
    foreach ($err in $validationErrors) {
        Write-FailureMessage "FAILED: $err"
    }
    exit 2
}

if ($validationErrors.Count -gt 0) {
    foreach ($err in $validationErrors) {
        Write-FailureMessage "FAILED: $err"
    }
    exit 1
}

Write-Output 'PASS: Mailer load qualification report validated (sustained=1800s@10/s, burst=10s@50/s, persisted=18503). Valid metrics alone cannot qualify a host or artifact.'
exit 0
