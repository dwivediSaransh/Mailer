<#
.SYNOPSIS
    Restore a pg_dump custom-format archive into a disposable local PostgreSQL database.

.DESCRIPTION
    MLR-0129: isolated restore for the Mailer disposable local database.

    Requires an explicit no-send disposable database confirmation and explicit
    worker-stopped confirmation. Refuses non-loopback or production-like targets,
    refuses the maintenance/template databases, refuses a non-empty target unless
    -Force is supplied, and reconciles the restored table set against the archive.

    Safety rules (fail closed):
      * Both -ConfirmNoSendDisposableDb and -ConfirmWorkersStopped must be supplied.
      * The target host must be loopback; production-like hosts/databases are refused.
      * The target database cannot be postgres, template0 or template1.
      * If a Mailer worker process is running, the restore is refused.
      * A target that already contains tables is refused unless -Force is supplied.
      * After restore, every table present in the archive must exist in the target.

.PARAMETER BackupFile
    Path to a custom-format pg_dump archive produced by local-backup.ps1.

.PARAMETER ConnectionString
    PostgreSQL keyword/value or URI connection string for the disposable target.
    The host must be loopback.

.PARAMETER ConfirmNoSendDisposableDb
    Required. Asserts the target is an isolated, no-send disposable database.

.PARAMETER ConfirmWorkersStopped
    Required. Asserts dispatch workers are stopped for the whole restore.

.PARAMETER Force
    Allow a restore into a non-empty target. The reconciliation still runs.

.PARAMETER ToolPath
    Directory containing pg_restore/psql. Defaults to PATH.

.PARAMETER LogPath
    Transcript path. Default: timestamped file under %TEMP%.

.EXAMPLE
    .\local-restore.ps1 -BackupFile C:\temp\mlr0129\mailer-backup.dump `
      -ConnectionString 'Host=127.0.0.1;Port=55432;Database=mlr0129_dst;Username=postgres' `
      -ConfirmNoSendDisposableDb -ConfirmWorkersStopped `
      -ToolPath 'C:\Program Files\PostgreSQL\18\bin'

.NOTES
    Exit codes: 0 success; 2 precondition/tooling failure; 3 safety refusal; 4 pg_restore failure.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BackupFile,

    [Parameter(Mandatory = $true)]
    [string]$ConnectionString,

    [switch]$ConfirmNoSendDisposableDb,

    [switch]$ConfirmWorkersStopped,

    [switch]$Force,

    [string]$ToolPath = '',

    [string]$LogPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ExitSuccess = 0
$script:ExitPrecondition = 2
$script:ExitSafety = 3
$script:ExitTool = 4

$script:WorkerProcesses = New-Object 'System.Collections.Generic.List[string]'
$script:ArchiveTableList = New-Object 'System.Collections.Generic.List[string]'
$script:TargetTableList = New-Object 'System.Collections.Generic.List[string]'

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8
}

function Stop-Run {
    param([int]$Code, [string]$Message)
    Write-Log $Message 'ERROR'
    Write-Log ('RESULT: failure exit {0}' -f $Code) 'ERROR'
    exit $Code
}

function Invoke-Native {
    param([string]$Exe, [string[]]$Arguments)
    Write-Log ('COMMAND: ' + $Exe + ' ' + ($Arguments -join ' '))
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $Exe @Arguments 2>&1
        $exitCode = $LASTEXITCODE
    } catch {
        $exitCode = 127
        $output = @('Unable to execute: ' + $_.Exception.Message)
    } finally {
        $ErrorActionPreference = $previous
    }
    foreach ($line in @($output)) {
        if ($null -ne $line -and -not [string]::IsNullOrWhiteSpace([string]$line)) {
            Write-Log ('  ' + $line.ToString())
        }
    }
    Write-Log ('EXIT: {0}' -f $exitCode)
    return @{ Output = @($output); ExitCode = $exitCode }
}

function Get-ConnectionStringParts {
    param([string]$Value)
    $parts = @{
        Host = ''
        Port = ''
        Database = ''
        Username = ''
        Password = ''
    }
    $trimmed = $Value.Trim()
        $trimmed = [regex]::Replace($trimmed, '(?<=\S)\s+(?=(?:host|port|dbname|database|user|username|password)\s*=)', ';')
        if ($trimmed -match '^(?i:post(?:gres)?)://') {
        $uri = $null
        if (-not [System.Uri]::TryCreate($trimmed, [System.UriKind]::Absolute, [ref]$uri)) {
            return $null
        }
        $parts.Host = $uri.Host
        if ($uri.Port -gt 0) { $parts.Port = [string]$uri.Port }
        if ($uri.AbsolutePath -and $uri.AbsolutePath.Length -gt 1) {
            $parts.Database = $uri.AbsolutePath.TrimStart('/')
        }
        $userInfo = $uri.UserInfo
        if ($userInfo) {
            $decoded = [System.Uri]::UnescapeDataString($userInfo)
            $sep = $decoded.IndexOf(':')
            if ($sep -gt 0) {
                $parts.Username = $decoded.Substring(0, $sep)
                $parts.Password = $decoded.Substring($sep + 1)
            } else {
                $parts.Username = $decoded
            }
        }
        return $parts
    }

    foreach ($pair in $trimmed.Split(';')) {
        if ([string]::IsNullOrWhiteSpace($pair)) { continue }
        $eq = $pair.IndexOf('=')
        if ($eq -le 0) { continue }
        $key = $pair.Substring(0, $eq).Trim()
        $val = $pair.Substring($eq + 1).Trim()
        if ($val.Length -ge 2 -and (($val.StartsWith('"') -and $val.EndsWith('"')) -or ($val.StartsWith("'") -and $val.EndsWith("'")))) {
            $val = $val.Substring(1, $val.Length - 2)
        }
        switch ($key.ToLowerInvariant()) {
            'host' { $parts.Host = $val }
            'port' { $parts.Port = $val }
            'dbname' { $parts.Database = $val }
            'database' { $parts.Database = $val }
            'user' { $parts.Username = $val }
            'username' { $parts.Username = $val }
            'password' { $parts.Password = $val }
        }
    }
    return $parts
}

function Test-IsLoopbackHost {
    param([string]$HostName)
    if ([string]::IsNullOrWhiteSpace($HostName)) { return $false }
    $value = $HostName.Trim()
    if ($value.StartsWith('[') -and $value.EndsWith(']')) { $value = $value.Substring(1, $value.Length - 2) }
    if ($value.Equals('localhost', [StringComparison]::OrdinalIgnoreCase) -or $value.EndsWith('.localhost', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    $address = $null
    if (-not [System.Net.IPAddress]::TryParse($value, [ref]$address)) { return $false }
    if ($address.AddressFamily -eq [System.Net.Sockets.AddressFamily]::InterNetworkV6) {
        return $address.Equals([System.Net.IPAddress]::IPv6Loopback)
    }
    $bytes = $address.GetAddressBytes()
    return ($bytes[0] -eq 127)
}

function Test-IsProductionLike {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $false }
    return ($Value -match '(?i)(rds\.amazonaws\.com|amazonaws\.com|prod(?:uction)?|primary)')
}

function Format-SafeConnectionString {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return '<empty>' }
    return [regex]::Replace($Value, '(?i)(password\s*=\s*)([^;]+)', '$1***')
}

function Get-ProcessCommandLine {
    param([string]$ProcessId)
    try {
        $record = Get-CimInstance -ClassName Win32_Process -Filter ("ProcessId = {0}" -f $ProcessId) -ErrorAction Stop
        if ($null -ne $record) { return [string]$record.CommandLine }
    } catch {
        return ''
    }
    return ''
}

function Test-WorkerRunning {
    $script:WorkerProcesses.Clear()
    try {
        $processes = Get-Process -ErrorAction SilentlyContinue
    } catch {
        $processes = @()
    }
    foreach ($process in @($processes)) {
        if ($null -eq $process) { continue }
        $name = [string]$process.ProcessName
        $path = ''
        try { $path = [string]$process.Path } catch { $path = '' }
        if ($name -match 'Mailer\.Worker' -or $path -match 'Mailer\.Worker\.dll') {
            $script:WorkerProcesses.Add(('process {0} (pid {1})' -f $name, $process.Id))
            continue
        }
        if ($name -in @('dotnet', 'Mailer.Worker')) {
            $commandLine = Get-ProcessCommandLine -ProcessId $process.Id
            if ($commandLine -match 'Mailer\.Worker\.dll') {
                $script:WorkerProcesses.Add(('process {0} (pid {1}) runs Mailer.Worker.dll' -f $name, $process.Id))
            }
        }
    }
    return ($script:WorkerProcesses.Count -gt 0)
}

function Get-TargetTableList {
    param([string]$PsqlExe, [string[]]$TargetArgs)
    $script:TargetTableList = New-Object 'System.Collections.Generic.List[string]'
    $result = Invoke-Native -Exe $PsqlExe -Arguments (
        @('--tuples-only', '--no-align', '--no-password') + $TargetArgs + @(
            '-c', "SELECT schemaname || '.' || tablename FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY 1;"
        )
    )
    if ($result.ExitCode -ne 0) { return $false }
    foreach ($line in @($result.Output)) {
        if ($null -eq $line) { continue }
        $value = [string]$line
        if ([string]::IsNullOrWhiteSpace($value)) { continue }
        $value = $value.Trim()
        if ($value.StartsWith('\')) { continue }
        $value = $value -replace '"', ''
        $script:TargetTableList.Add($value.ToLowerInvariant())
    }
    return $true
}

function Get-ArchiveTableList {
    param([string]$RestoreExe, [string]$DumpFile)
    $script:ArchiveTableList = New-Object 'System.Collections.Generic.List[string]'
        $result = Invoke-Native -Exe $RestoreExe -Arguments @('--list', $DumpFile)
        if ($result.ExitCode -ne 0) { return $false }
        foreach ($line in @($result.Output)) {
            if ($null -eq $line) { continue }
            $text = [string]$line
            if ($text -notmatch '^\s*\d+;\s*\d+\s+\d+\s+(.*)$') { continue }
            $parts = $Matches[1].Trim() -split '\s+'
            # TOC line: OID; catalog OID; table OID; TYPE schema name [owner]
            if ($parts.Count -lt 3) { continue }
            if ($parts[0] -ne 'TABLE') { continue }
                        if ($parts[1] -eq 'DATA') { continue }
                        if ($parts.Count -lt 4) { continue }
            $schema = $parts[1]
            $name = $parts[2]
            $script:ArchiveTableList.Add((($schema + '.' + $name) -replace '"', '').ToLowerInvariant())
        }
        return $true
}

# ---------------------------------------------------------------------------
# Log setup and preflight
# ---------------------------------------------------------------------------
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Join-Path $env:TEMP ('mailer-local-restore-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
$script:LogFile = $LogPath
$logDirectory = Split-Path -Parent $LogPath
if ($logDirectory -and -not (Test-Path -LiteralPath $logDirectory)) {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
}

Write-Log 'MLR-0129 local restore: isolated no-send database + RTO record'
Write-Log ('backup file: ' + $BackupFile)
Write-Log ('target: ' + (Format-SafeConnectionString $ConnectionString))

if (-not $ConfirmNoSendDisposableDb) {
    Stop-Run $script:ExitSafety 'Restore requires -ConfirmNoSendDisposableDb: the target must be an isolated no-send disposable database.'
}
if (-not $ConfirmWorkersStopped) {
    Stop-Run $script:ExitSafety 'Restore requires -ConfirmWorkersStopped: dispatch workers must be stopped for the whole restore.'
}

if (-not (Test-Path -LiteralPath $BackupFile)) {
    Stop-Run $script:ExitPrecondition ('Backup file not found: ' + $BackupFile)
}
$backupItem = Get-Item -LiteralPath $BackupFile
if ($backupItem.Length -le 0) {
    Stop-Run $script:ExitPrecondition ('Backup file is empty: ' + $BackupFile)
}

$toolDirectory = $ToolPath
if ([string]::IsNullOrWhiteSpace($toolDirectory)) { $toolDirectory = $env:PATH }
$toolLabel = if ([string]::IsNullOrWhiteSpace($ToolPath)) { 'PATH' } else { $ToolPath }
if ([string]::IsNullOrWhiteSpace($toolDirectory)) { Stop-Run $script:ExitPrecondition 'No tool path available for pg_restore/psql.' }
$pgRestore = Join-Path $toolDirectory 'pg_restore.exe'
if (-not (Test-Path -LiteralPath $pgRestore)) { $pgRestore = 'pg_restore' }
$psql = Join-Path $toolDirectory 'psql.exe'
if (-not (Test-Path -LiteralPath $psql)) { $psql = 'psql' }

foreach ($tool in @($pgRestore, $psql)) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
        Stop-Run $script:ExitPrecondition ('Required PostgreSQL tool not found: ' + $tool + ' (looked in ' + $toolLabel + '). Set -ToolPath to the PostgreSQL bin directory.')
    }
}

# ---------------------------------------------------------------------------
# Target validation and worker guard
# ---------------------------------------------------------------------------
$parts = Get-ConnectionStringParts -Value $ConnectionString
if ($null -eq $parts) {
    Stop-Run $script:ExitPrecondition 'Connection string is not a parseable keyword/value or URI string.'
}
if ([string]::IsNullOrWhiteSpace($parts.Host)) {
    Stop-Run $script:ExitPrecondition 'Connection string has no host; a loopback host is required.'
}
if (-not (Test-IsLoopbackHost -HostName $parts.Host)) {
    Stop-Run $script:ExitSafety ('Refusing non-loopback restore target host: ' + $parts.Host)
}
if (Test-IsProductionLike -Value $parts.Host) {
    Stop-Run $script:ExitSafety ('Refusing production-like restore target host: ' + $parts.Host)
}
if ([string]::IsNullOrWhiteSpace($parts.Database)) {
    Stop-Run $script:ExitPrecondition 'Connection string has no database; a disposable target database is required.'
}
if ($parts.Database -match '(?i)^(postgres|template0|template1)$') {
    Stop-Run $script:ExitSafety ('Refusing maintenance/template database target: ' + $parts.Database)
}
if (Test-IsProductionLike -Value $parts.Database) {
    Stop-Run $script:ExitSafety ('Refusing production-like restore target database name: ' + $parts.Database)
}

$workersRunning = Test-WorkerRunning
if ($workersRunning) {
    Stop-Run $script:ExitSafety ('Refusing restore: Mailer worker process(es) still running: ' + ($script:WorkerProcesses -join '; '))
}
Write-Log 'PASS no Mailer worker process is running'

$targetArgs = New-Object 'System.Collections.Generic.List[string]'
if (-not [string]::IsNullOrWhiteSpace($parts.Host)) { $targetArgs.Add('-h'); $targetArgs.Add($parts.Host) }
if (-not [string]::IsNullOrWhiteSpace($parts.Port)) { $targetArgs.Add('-p'); $targetArgs.Add($parts.Port) }
if (-not [string]::IsNullOrWhiteSpace($parts.Username)) { $targetArgs.Add('-U'); $targetArgs.Add($parts.Username) }
if (-not [string]::IsNullOrWhiteSpace($parts.Database)) { $targetArgs.Add('-d'); $targetArgs.Add($parts.Database) }
if (-not [string]::IsNullOrWhiteSpace($parts.Password)) { $env:PGPASSWORD = $parts.Password }

# ---------------------------------------------------------------------------
# Archive and target reconciliation (pre-check)
# ---------------------------------------------------------------------------
if (-not (Get-ArchiveTableList -RestoreExe $pgRestore -DumpFile $BackupFile)) {
    Stop-Run $script:ExitPrecondition 'Backup file is not a readable pg_dump custom archive (pg_restore --list failed).'
}
$archiveTables = $script:ArchiveTableList
Write-Log ('PASS archive readable: {0} table entr(y/ies)' -f $archiveTables.Count)

if (-not (Get-TargetTableList -PsqlExe $psql -TargetArgs $targetArgs)) {
    Stop-Run $script:ExitPrecondition 'Could not query the target database; check the connection string and PostgreSQL availability.'
}
$targetTables = $script:TargetTableList
if ($targetTables.Count -gt 0 -and -not $Force) {
    $firstTargets = (@($targetTables | Select-Object -First 5) -join ', ')
    Stop-Run $script:ExitSafety ('Target database is not empty ({0} object(s)); use -Force only after inspection. First: {1}' -f $targetTables.Count, $firstTargets)
}
Write-Log ('PASS target is empty' + $(if ($Force -and $targetTables.Count -gt 0) { ' (non-empty allowed by -Force)' } else { '' }))

# ---------------------------------------------------------------------------
# Restore
# ---------------------------------------------------------------------------
$startedUtc = (Get-Date).ToUniversalTime()
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
$restoreResult = Invoke-Native -Exe $pgRestore -Arguments (@(
    '--clean',
    '--if-exists',
    '--no-owner',
    '--no-privileges',
    '--exit-on-error'
) + $targetArgs.ToArray() + @($BackupFile))
$stopwatch.Stop()

if ($restoreResult.ExitCode -ne 0) {
    Stop-Run $script:ExitTool ('pg_restore failed with exit code ' + $restoreResult.ExitCode + '.')
}

# ---------------------------------------------------------------------------
# Reconciliation (post-check)
# ---------------------------------------------------------------------------
if (-not (Get-TargetTableList -PsqlExe $psql -TargetArgs $targetArgs)) {
    Stop-Run $script:ExitTool 'Restore completed but the target table list could not be read.'
}
$restoredTables = $script:TargetTableList

$missing = @()
foreach ($table in $archiveTables) {
    if ($restoredTables -notcontains $table) { $missing += $table }
}
$extra = @()
foreach ($table in $restoredTables) {
    if ($archiveTables -notcontains $table) { $extra += $table }
}

$completedUtc = (Get-Date).ToUniversalTime()

if ($missing.Count -gt 0) {
    Write-Log ('MISSING after restore: ' + ($missing -join ', ')) 'ERROR'
    Stop-Run $script:ExitTool ('Restore reconciliation failed: {0} archive table(s) missing from the target.' -f $missing.Count)
}
if ($extra.Count -gt 0) {
    Write-Log ('WARN target objects not in archive (left in place): ' + ($extra -join ', ')) 'WARN'
}

$sha256 = (Get-FileHash -LiteralPath $BackupFile -Algorithm SHA256).Hash
$summary = [pscustomobject]@{
    story          = 'MLR-0129'
    operation      = 'restore'
    backupFile     = $BackupFile
    backupSha256   = $sha256
    target         = [pscustomobject]@{
        host     = $parts.Host
        port     = $parts.Port
        database = $parts.Database
        username = $parts.Username
    }
    noSendDisposableDb = [bool]$ConfirmNoSendDisposableDb
    workersStopped    = [bool]$ConfirmWorkersStopped
    archiveTables     = $archiveTables.Count
    restoredTables    = $restoredTables.Count
    extraObjectsLeft  = $extra.Count
    rto               = [pscustomobject]@{
        startedUtc   = $startedUtc.ToString('o')
        completedUtc = $completedUtc.ToString('o')
        durationMs   = [int64]$stopwatch.ElapsedMilliseconds
    }
    completedAtUtc = $completedUtc.ToString('o')
}

$summaryJson = $summary | ConvertTo-Json -Depth 5
Write-Log 'SUMMARY:'
Write-Log $summaryJson
Write-Host $summaryJson

$reportDirectory = Split-Path -Parent $BackupFile
if ([string]::IsNullOrWhiteSpace($reportDirectory)) { $reportDirectory = (Get-Location).Path }
$reportPath = Join-Path $reportDirectory ('restore-' + [IO.Path]::GetFileNameWithoutExtension($BackupFile) + '.json')
Set-Content -LiteralPath $reportPath -Value $summaryJson -Encoding UTF8
Write-Log ('RTO record written: ' + $reportPath)
Write-Log ('PASS restore exit 0: {0} archive tables, {1} restored tables, 0 missing' -f $archiveTables.Count, $restoredTables.Count)
exit $script:ExitSuccess