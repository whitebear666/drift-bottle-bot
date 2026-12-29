param([string] $ApiDll = (Join-Path $PSScriptRoot '..\src\Api\bin\Release\net10.0\Api.dll'))

$ErrorActionPreference = 'Stop'
$apiDll = (Resolve-Path -LiteralPath $ApiDll).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('drift-portal-smoke-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$envValues = @{
    ASPNETCORE_URLS = "http://127.0.0.1:$port"
    ASPNETCORE_ENVIRONMENT = 'Development'
    Database__Path = (Join-Path $root 'data/smoke.db')
    AdminWeb__KeyRingPath = (Join-Path $root 'keys')
    Telegram__BotToken = '123456:TEST'
    AdminWeb__Username = 'smoke-admin'
    AdminWeb__PasswordHash = 'pbkdf2-sha256$200000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA='
    Moderation__AdminUserIds__0 = '900'
    BlindExchange__Enabled = 'true'
    BlindExchange__ManualReviewOperationsConfirmed = 'true'
    BlindExchange__ParticipantPortalUrl = 'https://exchange.driftbottle.org/exchange'
}
$old = @{}
$server = $null
$client = [Net.Http.HttpClient]::new()
try {
    foreach ($key in $envValues.Keys) {
        $old[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $envValues[$key], 'Process')
    }
    $window = @{}
    if ($IsWindows) { $window.WindowStyle = 'Hidden' }
    $server = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
        @window -PassThru -RedirectStandardOutput (Join-Path $root 'out.log') -RedirectStandardError (Join-Path $root 'err.log')
    $base = "http://127.0.0.1:$port"
    $ready = $false
    for ($i = 0; $i -lt 60; $i++) {
        if ($server.HasExited) { throw "API exited before readiness: $(Get-Content (Join-Path $root 'err.log') -Raw)" }
        try {
            $response = $client.GetAsync("$base/health/live").GetAwaiter().GetResult()
            $ready = $response.IsSuccessStatusCode
            $response.Dispose()
            if ($ready) { break }
        } catch { }
        Start-Sleep -Milliseconds 500
    }
    if (-not $ready) { throw 'API did not become ready.' }
    $page = $client.GetAsync("$base/exchange").GetAwaiter().GetResult()
    if ([int]$page.StatusCode -ne 200) { throw 'Portal page unavailable.' }
    $page.Dispose()
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "$base/exchange/photo/$([guid]::NewGuid())")
    $request.Headers.Add('X-Telegram-Init-Data', 'auth_date=1&hash=invalid')
    $denied = $client.SendAsync($request).GetAwaiter().GetResult()
    if ([int]$denied.StatusCode -ne 401) { throw "Invalid signature returned $([int]$denied.StatusCode)." }
    $denied.Dispose(); $request.Dispose()
    $date = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $user = '{"id":123,"first_name":"Smoke"}'
    $check = "auth_date=$date`nuser=$user"
    $key = [Security.Cryptography.HMACSHA256]::HashData([Text.Encoding]::UTF8.GetBytes('WebAppData'), [Text.Encoding]::UTF8.GetBytes('123456:TEST'))
    $hash = [Convert]::ToHexString([Security.Cryptography.HMACSHA256]::HashData($key, [Text.Encoding]::UTF8.GetBytes($check))).ToLowerInvariant()
    $signed = "auth_date=$date&user=$([Uri]::EscapeDataString($user))&hash=$hash"
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "$base/exchange/photo/$([guid]::NewGuid())")
    $request.Headers.Add('X-Telegram-Init-Data', $signed)
    $denied = $client.SendAsync($request).GetAwaiter().GetResult()
    if ([int]$denied.StatusCode -ne 404) { throw "Signed nonmember returned $([int]$denied.StatusCode)." }
    $denied.Dispose(); $request.Dispose()
    Write-Output 'Portal HTTP smoke passed: invalid signature rejected and signed nonmember denied.'
} finally {
    $client.Dispose()
    if ($null -ne $server) {
        if (-not $server.HasExited) { Stop-Process -Id $server.Id; $server.WaitForExit() }
        $server.Dispose()
    }
    foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
    Remove-Item -LiteralPath $root -Recurse -Force
}
