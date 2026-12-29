param([string] $BotDll = (Join-Path $PSScriptRoot '../src/Bot/bin/Release/net10.0/Bot.dll'))

$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path -LiteralPath $BotDll).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('drift-bot-host-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null

function Invoke-HostCheck([string] $token, [string] $database = 'smoke.db', [switch] $InvalidReviewer) {
    $start = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($dll)
    $start.ArgumentList.Add('--validate-host')
    $start.WorkingDirectory = Split-Path $dll -Parent
    foreach ($name in @($start.Environment.Keys)) {
        if ($name -match '^(Telegram__|Database__|Moderation__|BlindExchange__)') {
            $start.Environment.Remove($name) | Out-Null
        }
    }
    $start.Environment['DOTNET_ENVIRONMENT'] = 'Production'
    $start.Environment['Database__Path'] = Join-Path $root $database
    $start.Environment['Moderation__AdminUserIds__0'] = '900'
    $start.Environment['BlindExchange__Enabled'] = 'false'
    if ($InvalidReviewer) {
        $start.Environment['BlindExchange__WebReviewerTelegramUserId'] = '901'
        $start.Environment['BlindExchange__WebReviewerUsername'] = 'reviewer'
    }
    $start.Environment['Telegram__BotToken'] = $token
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(30000)) {
            $process.Kill($true)
            throw 'Bot host validation timed out.'
        }
        return @{ Code = $process.ExitCode; Output = $stdout.GetAwaiter().GetResult(); Error = $stderr.GetAwaiter().GetResult() }
    }
    finally { $process.Dispose() }
}

try {
    $valid = Invoke-HostCheck '123456:offline-test-token'
    if ($valid.Code -ne 0 -or $valid.Output -notmatch 'polling was not started') {
        throw "Bot host validation failed: $($valid.Error)"
    }
    # Empty environment values can be removed by the OS, exposing user-secrets fallback.
    $missing = Invoke-HostCheck ' ' 'missing-token.db'
    if ($missing.Code -eq 0 -or $missing.Error -notmatch 'Missing Telegram:BotToken') {
        throw "Bot host missing-token check failed (exit $($missing.Code)): $($missing.Output) $($missing.Error)"
    }
    if (Test-Path -LiteralPath (Join-Path $root 'missing-token.db')) {
        throw 'Missing token caused database initialization.'
    }
    $reviewer = Invoke-HostCheck '123456:offline-test-token' 'invalid-reviewer.db' -InvalidReviewer
    if ($reviewer.Code -eq 0 -or $reviewer.Error -notmatch 'Web blind reviewer requires' -or
        (Test-Path -LiteralPath (Join-Path $root 'invalid-reviewer.db'))) {
        throw 'Bot host did not reject invalid reviewer binding before database initialization.'
    }
    $target = Join-Path $root 'storage-target'
    $link = Join-Path $root 'storage-link'
    New-Item -ItemType Directory -Path $target | Out-Null
    if ($IsWindows) {
        New-Item -ItemType Junction -Path $link -Target $target | Out-Null
    } else {
        New-Item -ItemType SymbolicLink -Path $link -Target $target | Out-Null
    }
    try {
        $linked = Invoke-HostCheck '123456:offline-test-token' 'storage-link/linked.db'
        if ($linked.Code -eq 0 -or $linked.Error -notmatch 'symbolic links or junctions') {
            throw 'Bot host did not reject a linked production database path.'
        }
        if (Test-Path -LiteralPath (Join-Path $target 'linked.db')) {
            throw 'Linked database path caused database initialization.'
        }
    }
    finally { [IO.Directory]::Delete($link) }
    Write-Output 'Bot host smoke passed: production DI, missing token and linked storage checks validated without polling.'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
