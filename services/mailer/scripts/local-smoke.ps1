<#
.SYNOPSIS
    Starts the private Mailer local compose fixtures, verifies them, and tears the project down.

.DESCRIPTION
    MLR-0017 local environment startup smoke. Operates only on the compose-scoped
    "mailer-local" project with loopback-published fixtures. It does not install
    software, start Docker, kill host processes, or touch other compose projects.

.PARAMETER KeepRunning
    Leave the mailer-local project running after a successful smoke. Default is
    teardown with volumes so the disposable database is discarded.

.PARAMETER PostgresPort
    Loopback port for PostgreSQL. Default: compose default (5432).
.PARAMETER MailpitSmtpPort
    Loopback port for the Mailpit SMTP fixture. Default: compose default (1025).
.PARAMETER MailpitUiPort
    Loopback port for the Mailpit HTTP UI/API. Default: compose default (8025).
.PARAMETER ElasticmqPort
    Loopback port for the ElasticMQ queue fixture. Default: compose default (9324).
.PARAMETER DatabaseUser
    PostgreSQL user for the readiness query. Default: mailer.
.PARAMETER DatabaseName
    PostgreSQL database for the readiness query. Default: mailer.
.PARAMETER LogPath
    Optional log file. Default: a timestamped file under %TEMP%.

.EXAMPLE
    .\local-smoke.ps1

.EXAMPLE
    .\local-smoke.ps1 -PostgresPort 55432 -MailpitSmtpPort 11025 -MailpitUiPort 18025 -ElasticmqPort 19324 -LogPath C:\temp\mlr-0017.log
#>
[CmdletBinding()]
param(
    [switch]$KeepRunning,
    [int]$PostgresPort = 0,
    [int]$MailpitSmtpPort = 0,
    [int]$MailpitUiPort = 0,
    [int]$ElasticmqPort = 0,
    [string]$DatabaseUser = 'mailer',
    [string]$DatabaseName = 'mailer',
    [string]$LogPath = ''
)

$ErrorActionPreference = 'Stop'
$Project = 'mailer-local'
$ComposeFile = (Resolve-Path (Join-Path $PSScriptRoot '..\compose.yaml')).Path
$Services = @('postgres', 'mailpit', 'elasticmq')

if (-not $LogPath) {
    $LogPath = Join-Path $env:TEMP ('mailer-local-smoke-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$script:LogFile = $LogPath

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8
}

function Invoke-Native {
    param([string[]]$CommandLine)
    $previousErrorActionPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $output = & $CommandLine[0] @($CommandLine[1..($CommandLine.Length - 1)]) 2>&1
        $exitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previousErrorActionPreference
    }
    return @{ Output = @($output); ExitCode = $exitCode }
}

function Invoke-Checked {
    param([string]$Description, [string[]]$CommandLine)
    Write-Log ("$Description :: " + ($CommandLine -join ' '))
    $result = Invoke-Native -CommandLine $CommandLine
    foreach ($line in $result.Output) {
        if ($null -ne $line) { Write-Log ("  " + $line.ToString()) }
    }
    if ($result.ExitCode -ne 0) {
        throw ("{0} failed with exit code {1}" -f $Description, $result.ExitCode)
    }
}

function Test-PortAvailable {
    param([int]$Port)
    $listener = New-Object System.Net.Sockets.TcpListener([System.Net.IPAddress]::Loopback, $Port)
    try {
        $listener.Start()
        $listener.Stop()
        return $true
    } catch {
        return $false
    }
}

function Test-Tcp {
    param([string]$Target, [int]$Port)
    $client = New-Object System.Net.Sockets.TcpClient
    try {
        return $client.ConnectAsync($Target, $Port).Wait(2000)
    } catch {
        return $false
    } finally {
        $client.Close()
    }
}

function Test-HttpOk {
    param([string]$Url)
    try {
        $response = Invoke-WebRequest -Uri $Url -Method Head -UseBasicParsing -TimeoutSec 3
        return ($response.StatusCode -eq 200)
    } catch {
        return $false
    }
}

function Wait-Until {
    param([int]$TimeoutSeconds, [scriptblock]$Condition, [string]$Description)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            if (& $Condition) { return $true }
        } catch {
            Write-Log ("  condition error: " + $_.Exception.Message) 'DEBUG'
        }
        Start-Sleep -Milliseconds 500
    }
    Write-Log ("Timed out waiting for: " + $Description) 'ERROR'
    return $false
}

function Get-ServiceRows {
    $result = Invoke-Native -CommandLine @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'ps', '--format', '{{.Service}}|{{.State}}|{{.Health}}')
    if ($result.ExitCode -ne 0) { return ,@{} }
    $rows = @{}
    foreach ($line in $result.Output) {
        if ($null -eq $line -or -not ($line -is [string])) { continue }
        $trimmed = $line.Trim()
        if (-not $trimmed) { continue }
        $parts = $trimmed -split '\|'
        if ($parts.Count -ge 3) { $rows[$parts[0]] = @{ State = $parts[1]; Health = $parts[2] } }
    }
    return ,$rows
}

function Test-ContainersRunning {
    $rows = Get-ServiceRows
    foreach ($service in $Services) {
        if (-not $rows.ContainsKey($service)) { return $false }
        if ($rows[$service].State -ne 'running') { return $false }
        if ($service -eq 'postgres' -and $rows[$service].Health -ne 'healthy') { return $false }
    }
    return $true
}

function Test-PostgresReady {
    $result = Invoke-Native -CommandLine @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'exec', '-T', 'postgres', 'pg_isready', '-U', $DatabaseUser, '-d', $DatabaseName)
    return ($result.ExitCode -eq 0)
}

function Show-ContainerDiagnostics {
    Write-Log '--- container status ---'
    Invoke-Checked 'compose ps' @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'ps')
    foreach ($service in $Services) {
        Write-Log ("--- last log lines: " + $service + " ---")
        & docker compose -f $ComposeFile -p $Project logs --tail 30 $service 2>&1 | ForEach-Object { Write-Log ("  " + $_.ToString()) }
    }
}

function Send-TestMessage {
    param([string]$Server, [int]$Port, [string]$From, [string]$To, [string]$Subject)
    $message = New-Object System.Net.Mail.MailMessage
    $message.From = $From
    $message.To.Add($To)
    $message.Subject = $Subject
    $message.Body = 'Mailer local smoke - private fixture only'
    $smtp = New-Object System.Net.Mail.SmtpClient($Server, $Port)
    try {
        $smtp.Send($message)
    } finally {
        $smtp.Dispose()
        $message.Dispose()
    }
}

try {
    Write-Log "MLR-0017 local environment smoke starting (project $Project)"
    Write-Log ("compose file: " + $ComposeFile)

    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        throw 'docker CLI not found in PATH. The smoke does not install Docker; start Docker Desktop or a local Docker Engine and re-run.'
    }
    $composeVersion = & docker compose version 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw 'docker compose v2 is not available. The smoke does not install Compose; install/start a Docker Engine with the Compose plugin and re-run.'
    }
    $dockerVersion = & docker --version 2>&1
    Write-Log ("docker: " + ($dockerVersion -join ' '))
    Write-Log ("compose: " + ($composeVersion -join ' '))
    $serverVersion = & docker info --format '{{.ServerVersion}}' 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw ("Docker daemon is not reachable: " + ($serverVersion -join ' '))
    }
    Write-Log ("daemon: " + ($serverVersion -join ' '))

    $imageResult = Invoke-Native -CommandLine @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'config', '--images')
    if ($imageResult.ExitCode -ne 0) {
        throw 'Could not resolve the compose images (docker compose config --images failed).'
    }
    $requiredImages = @($imageResult.Output | Where-Object { $null -ne $_ -and $_.ToString().Trim() } | ForEach-Object { $_.ToString().Trim() } | Select-Object -Unique)
    foreach ($image in $requiredImages) {
        $inspect = Invoke-Native -CommandLine @('docker', 'image', 'inspect', $image)
        if ($inspect.ExitCode -ne 0) {
            throw ("Required local image is not present: " + $image + ". Run the explicit pull command 'docker compose -f " + $ComposeFile + " -p " + $Project + " pull' and re-run; the smoke does not pull or install anything implicitly.")
        }
    }
    Write-Log ("PASS required images present locally: " + ($requiredImages -join ', '))

    if ($PostgresPort -gt 0) { $env:POSTGRES_HOST_PORT = [string]$PostgresPort }
    if ($MailpitSmtpPort -gt 0) { $env:MAILPIT_SMTP_PORT = [string]$MailpitSmtpPort }
    if ($MailpitUiPort -gt 0) { $env:MAILPIT_UI_PORT = [string]$MailpitUiPort }
    if ($ElasticmqPort -gt 0) { $env:ELASTICMQ_PORT = [string]$ElasticmqPort }

    $effectivePostgresPort = if ($PostgresPort -gt 0) { $PostgresPort } else { 5432 }
    $effectiveMailpitSmtpPort = if ($MailpitSmtpPort -gt 0) { $MailpitSmtpPort } else { 1025 }
    $effectiveMailpitUiPort = if ($MailpitUiPort -gt 0) { $MailpitUiPort } else { 8025 }
    $effectiveElasticmqPort = if ($ElasticmqPort -gt 0) { $ElasticmqPort } else { 9324 }

$ports = @(
        @{ Name = 'PostgreSQL'; Param = 'Postgres'; Port = $effectivePostgresPort },
        @{ Name = 'Mailpit SMTP'; Param = 'MailpitSmtp'; Port = $effectiveMailpitSmtpPort },
        @{ Name = 'Mailpit UI'; Param = 'MailpitUi'; Port = $effectiveMailpitUiPort },
        @{ Name = 'ElasticMQ'; Param = 'Elasticmq'; Port = $effectiveElasticmqPort }
    )
    foreach ($entry in $ports) {
        if (-not (Test-PortAvailable -Port $entry.Port)) {
            throw ("Port {0} ({1}) is already in use on 127.0.0.1. Choose another loopback port with -{2}Port; the smoke never kills a host listener." -f $entry.Port, $entry.Name, $entry.Param)
        }
    }
    Write-Log ("loopback ports: postgres={0}, mailpit-smtp={1}, mailpit-ui={2}, elasticmq={3}" -f $ports[0].Port, $ports[1].Port, $ports[2].Port, $ports[3].Port)

    Invoke-Checked 'compose up -d' @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'up', '-d')

    if (-not (Wait-Until -TimeoutSeconds 60 -Condition { Test-ContainersRunning } -Description 'all owned containers running (postgres healthy)')) {
        Show-ContainerDiagnostics
        throw 'Owned containers did not reach the expected running/healthy state.'
    }
    Write-Log 'PASS owned containers running; postgres healthy'

    $pgReady = Wait-Until -TimeoutSeconds 60 -Condition { Test-PostgresReady } -Description 'PostgreSQL accepting connections'
    if (-not $pgReady) {
        Show-ContainerDiagnostics
        throw 'PostgreSQL did not accept connections.'
    }
    Write-Log 'PASS PostgreSQL accepting connections'
    Invoke-Checked 'postgres smoke query' @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'exec', '-T', 'postgres', 'psql', '-U', $DatabaseUser, '-d', $DatabaseName, '-v', 'ON_ERROR_STOP=1', '-c', 'SELECT 1 AS smoke;')
    Write-Log 'PASS disposable database query succeeds'

    $smtpReady = Wait-Until -TimeoutSeconds 60 -Condition { Test-Tcp -Target '127.0.0.1' -Port $ports[1].Port } -Description 'Mailpit SMTP port'
    if (-not $smtpReady) {
        Show-ContainerDiagnostics
        throw 'Mailpit SMTP fixture is not accepting TCP connections.'
    }
    $uiReady = Wait-Until -TimeoutSeconds 60 -Condition { Test-HttpOk -Url ("http://127.0.0.1:{0}/" -f $ports[2].Port) } -Description 'Mailpit UI/API'
    if (-not $uiReady) {
        Show-ContainerDiagnostics
        throw 'Mailpit HTTP fixture is not returning 200.'
    }
    Write-Log 'PASS Mailpit SMTP and HTTP fixtures reachable'

    $queueReady = Wait-Until -TimeoutSeconds 60 -Condition {
        $response = Invoke-WebRequest -Uri ('http://127.0.0.1:{0}/?Action=ListQueues' -f $ports[3].Port) -UseBasicParsing -TimeoutSec 3
        ($response.StatusCode -eq 200)
    } -Description 'ElasticMQ SQS ListQueues'
    if (-not $queueReady) {
        Show-ContainerDiagnostics
        throw 'ElasticMQ did not answer SQS ListQueues with 200.'
    }
    Write-Log 'PASS ElasticMQ SQS fixture reachable'

    $before = (Invoke-RestMethod -Uri ('http://127.0.0.1:{0}/api/v1/messages?limit=1' -f $ports[2].Port)).total
    $subject = 'MLR-0017 private fixture smoke {0}' -f (Get-Date -Format 'yyyyMMddHHmmss')
    Send-TestMessage -Server '127.0.0.1' -Port $ports[1].Port -From 'smoke@local.invalid' -To 'smoke@example.invalid' -Subject $subject
    $delivered = Wait-Until -TimeoutSeconds 30 -Condition {
        $current = (Invoke-RestMethod -Uri ('http://127.0.0.1:{0}/api/v1/messages?limit=1' -f $ports[2].Port)).total
        ($current -gt $before)
    } -Description 'Mailpit delivering the private SMTP message'
    if (-not $delivered) {
        throw 'Mailpit did not record the SMTP smoke message.'
    }
    $after = (Invoke-RestMethod -Uri ('http://127.0.0.1:{0}/api/v1/messages?limit=1' -f $ports[2].Port)).total
    Write-Log ("PASS private SMTP fixture delivered a message (mailbox count {0} -> {1})" -f $before, $after)
    Write-Log 'PASS private fixture only: .invalid addresses, no live provider or recipient'

    if ($KeepRunning) {
        Write-Log 'SMOKE PASS; leaving mailer-local running (--keep-running)'
        exit 0
    }

    Invoke-Checked 'compose down -v (this project only)' @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'down', '--volumes', '--remove-orphans')
    $remaining = & docker compose -f $ComposeFile -p $Project ps --format '{{.Service}}' 2>&1
    if (@($remaining | Where-Object { $_ -and $_.Trim() }).Count -gt 0) {
        throw 'compose down left containers in the mailer-local project.'
    }
    Write-Log 'PASS teardown removed this compose project and its disposable database volume'
    Write-Log 'SMOKE PASS'
    exit 0
} catch {
    Write-Log ("SMOKE FAIL: " + $_.Exception.Message) 'ERROR'
    if (-not $KeepRunning) {
        try {
            Invoke-Checked 'compose down -v after failure (this project only)' @('docker', 'compose', '-f', $ComposeFile, '-p', $Project, 'down', '--volumes', '--remove-orphans')
            Write-Log 'Teardown restored the local machine after the failure.'
        } catch {
            Write-Log ("Teardown also failed: " + $_.Exception.Message) 'ERROR'
        }
    }
    exit 3
} finally {
    Write-Log ("log: " + $script:LogFile)
}