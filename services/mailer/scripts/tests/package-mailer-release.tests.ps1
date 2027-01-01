[CmdletBinding()]
param([string]$PackageScript = (Join-Path $PSScriptRoot '../package-mailer-release.ps1'))

$ErrorActionPreference = 'Stop'
$parent = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).ProviderPath.TrimEnd([IO.Path]::DirectorySeparatorChar)
$scratch = Join-Path $parent ('mailer-release-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$expected = @{
    OutputPath = (Join-Path $scratch 'bundle'); Revision = ('a' * 40)
    SourceRef = 'refs/pull/10/merge'; RunId = '100'; RunAttempt = '2'
}
$inputs = @{}
$checks = 0

function Assert-Fails([scriptblock]$Action, [string]$Message) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -like "*$Message*") { return }
        throw
    }
    throw "Expected failure: $Message"
}

try {
    $samples = [ordered]@{
        ApiPath = 'Mailer.Api.exe'; OutboundPath = 'Mailer.Worker.exe'
        FeedbackPath = 'Mailer.Feedback.Worker.exe'; PortalPath = 'index.html'
    }
    foreach ($key in $samples.Keys) {
        $directory = Join-Path $scratch $key
        New-Item -ItemType Directory -Path $directory | Out-Null
        Set-Content -LiteralPath (Join-Path $directory $samples[$key]) -Value 'fixture payload'
        $inputs[$key] = $directory
    }

    & $PackageScript @expected @inputs | Out-Null
    & $PackageScript @expected -Verify | Out-Null
    $checks++

    $mismatch = $expected.Clone()
    $mismatch.RunAttempt = '3'
    Assert-Fails { & $PackageScript @mismatch -Verify } 'does not match the expected producer'
    $checks++

    Assert-Fails { & $PackageScript @expected @inputs } 'output must be new'
    $checks++

    $extras = Join-Path $expected.OutputPath 'unexpected.txt'
    Set-Content -LiteralPath $extras -Value 'not listed in the manifest'
    Assert-Fails { & $PackageScript @expected -Verify } 'missing or unexpected paths'
    Remove-Item -LiteralPath $extras
    $checks++

    $archive = Join-Path $expected.OutputPath 'mailer-api/runtime.zip'
    Add-Content -LiteralPath $archive -Value 'invalid payload modification'
    Assert-Fails { & $PackageScript @expected -Verify } 'archive digest mismatch'
    $checks++

    $separate = $expected.Clone()
    $separate.OutputPath = Join-Path $scratch 'must-not-build'
    $suspicious = Join-Path $inputs.ApiPath 'appsettings.Production.json'
    Set-Content -LiteralPath $suspicious -Value '{}'
    Assert-Fails { & $PackageScript @separate @inputs } 'Machine configuration or private key file is not portable'
    if (Test-Path -LiteralPath $separate.OutputPath) { throw 'Refused input created package output.' }
    Remove-Item -LiteralPath $suspicious
    $checks++

    $baseSettings = Join-Path $inputs.OutboundPath 'appsettings.json'
    Set-Content -LiteralPath $baseSettings -Value '{}'
    Assert-Fails { & $PackageScript @separate @inputs } 'Machine configuration or private key file is not portable'
    if (Test-Path -LiteralPath $separate.OutputPath) { throw 'Machine settings created package output.' }
    Remove-Item -LiteralPath $baseSettings
    $checks++

    $npmSettings = Join-Path $inputs.PortalPath '.npmrc'
    Set-Content -LiteralPath $npmSettings -Value '# fixture'
    Assert-Fails { & $PackageScript @separate @inputs } 'Machine configuration or private key file is not portable'
    if (Test-Path -LiteralPath $separate.OutputPath) { throw 'Registry settings created package output.' }
    Remove-Item -LiteralPath $npmSettings
    $checks++

    Remove-Item -LiteralPath (Join-Path $inputs.PortalPath $samples.PortalPath)
    Assert-Fails { & $PackageScript @separate @inputs } 'Missing component entry point: index.html'
    if (Test-Path -LiteralPath $separate.OutputPath) { throw 'Missing input created package output.' }
    $checks++

    Write-Output "$checks Mailer package checks passed."
}
finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    $directory = Get-Item -LiteralPath $resolved -Force
    if ($resolved -ne $scratch -or [IO.Path]::GetDirectoryName($resolved) -ne $parent -or
        $directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Refusing to remove a directory outside the owned package fixture.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
