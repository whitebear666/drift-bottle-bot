param([switch] $AuditDependencies)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$shell = (Get-Process -Id $PID).Path

function Invoke-Check([string] $name, [string] $command, [string[]] $arguments) {
    Write-Host "Running: $name"
    & $command @arguments
    if ($LASTEXITCODE -ne 0) { throw "$name failed (exit $LASTEXITCODE)." }
}

Push-Location $root
try {
    if ($AuditDependencies) {
        Invoke-Check 'NuGet restore and audit' 'dotnet' @('restore', 'DriftBottle.sln', '--force', '-p:EnforceNuGetAudit=true')
    }
    Invoke-Check 'Release build' 'dotnet' @('build', 'DriftBottle.sln', '-c', 'Release', '--no-restore', '-m:1', '-nr:false', '-p:UseSharedCompilation=false')
    Invoke-Check 'Release tests' 'dotnet' @('test', 'DriftBottle.sln', '-c', 'Release', '--no-build', '--no-restore', '-m:1', '-nr:false')
    foreach ($smoke in @('test-service-config.ps1', 'smoke-admin-login.ps1', 'smoke-bot-host.ps1', 'smoke-blind-portal.ps1')) {
        Invoke-Check $smoke $shell @('-NoProfile', '-File', (Join-Path $PSScriptRoot $smoke))
    }
    Invoke-Check 'Patch whitespace' 'git' @('diff', '--check')
    Write-Host 'Local verification passed. Production and real Telegram checks remain separate.'
}
finally { Pop-Location }
