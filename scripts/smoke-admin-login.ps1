$ErrorActionPreference = 'Stop'

$apiDll = Join-Path $PSScriptRoot '..\src\Api\bin\Release\net10.0\Api.dll'
if (-not (Test-Path -LiteralPath $apiDll)) {
    throw 'Build the solution in Release configuration before running this smoke test.'
}

$root = Join-Path $env:TEMP ('drift-admin-login-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$listener = [System.Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"

$environmentNames = @(
    'ASPNETCORE_URLS', 'ASPNETCORE_ENVIRONMENT', 'Database__Path', 'AdminWeb__KeyRingPath',
    'AdminWeb__Username', 'AdminWeb__Password'
)
$oldEnvironment = @{}
foreach ($name in $environmentNames) { $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }

$env:ASPNETCORE_URLS = $baseUrl
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Database__Path = Join-Path $root 'smoke.db'
$env:AdminWeb__KeyRingPath = Join-Path $root 'keys'
$env:AdminWeb__Username = 'smoke-admin'
$env:AdminWeb__Password = 'temporary-smoke-password'

$server = $null
$client = $null
$handler = $null
$anonymousClient = $null
$anonymousHandler = $null
$logIndex = 0

function Start-SmokeApi {
    $script:logIndex++
    $script:server = Start-Process dotnet -ArgumentList $script:apiDll -WorkingDirectory (Split-Path $script:apiDll -Parent) `
        -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $script:root "stdout-$script:logIndex.log") `
        -RedirectStandardError (Join-Path $script:root "stderr-$script:logIndex.log")

    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($script:server.HasExited) { throw 'API exited before becoming ready.' }
        try {
            $response = $script:client.GetAsync("$script:baseUrl/admin/login").GetAwaiter().GetResult()
            if ($response.IsSuccessStatusCode) {
                foreach ($path in @('/health/live', '/health/ready')) {
                    $health = $script:client.GetAsync("$script:baseUrl$path").GetAwaiter().GetResult()
                    if (-not $health.IsSuccessStatusCode) { throw "$path returned $([int]$health.StatusCode)." }
                    $health.Dispose()
                }
                foreach ($path in @('/WeatherForecast', '/swagger')) {
                    $unexpected = $script:anonymousClient.GetAsync("$script:baseUrl$path").GetAwaiter().GetResult()
                    if ([int]$unexpected.StatusCode -ne 404) { throw "Unexpected public route $path returned $([int]$unexpected.StatusCode)." }
                    $unexpected.Dispose()
                }
                $protectedPage = $script:anonymousClient.GetAsync("$script:baseUrl/admin").GetAwaiter().GetResult()
                if ([int]$protectedPage.StatusCode -ne 302) { throw "Unauthenticated /admin returned $([int]$protectedPage.StatusCode), expected 302." }
                $protectedPage.Dispose()
                $photoPreview = $script:anonymousClient.GetAsync("$script:baseUrl/admin/photo/$([guid]::NewGuid())").GetAwaiter().GetResult()
                if ([int]$photoPreview.StatusCode -ne 302) { throw "Unauthenticated photo preview returned $([int]$photoPreview.StatusCode), expected 302." }
                $photoPreview.Dispose()
                foreach ($path in @('/admin/bottle/delete', '/admin/report/review', '/admin/photo/resolve', '/admin/feedback/resolve', '/admin/user/ban', '/admin/user/unban', '/admin/logout')) {
                    $emptyForm = [System.Net.Http.FormUrlEncodedContent]::new([System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new())
                    $protectedAction = $script:anonymousClient.PostAsync("$script:baseUrl$path", $emptyForm).GetAwaiter().GetResult()
                    if ([int]$protectedAction.StatusCode -ne 302) { throw "Unauthenticated $path returned $([int]$protectedAction.StatusCode), expected 302." }
                    $protectedAction.Dispose(); $emptyForm.Dispose()
                }
                return $response
            }
            $response.Dispose()
        }
        catch { Start-Sleep -Milliseconds 250 }
        Start-Sleep -Milliseconds 100
    }
    throw 'API did not become ready.'
}

function Stop-SmokeApi {
    if ($null -ne $script:server -and -not $script:server.HasExited) {
        Stop-Process -Id $script:server.Id -Force
        $script:server.WaitForExit()
    }
    $script:server = $null
}

function Invoke-LoginPost([string]$Token, [string]$Password = 'wrong-password') {
    $fields = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new()
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('__RequestVerificationToken', $Token))
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('username', 'smoke-admin'))
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('password', $Password))
    $content = [System.Net.Http.FormUrlEncodedContent]::new($fields)
    try { return $script:client.PostAsync("$script:baseUrl/admin/login", $content).GetAwaiter().GetResult() }
    finally { $content.Dispose() }
}

try {
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.CookieContainer = [System.Net.CookieContainer]::new()
    $handler.AllowAutoRedirect = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $anonymousHandler = [System.Net.Http.HttpClientHandler]::new()
    $anonymousHandler.AllowAutoRedirect = $false
    $anonymousClient = [System.Net.Http.HttpClient]::new($anonymousHandler)

    $page = Start-SmokeApi
    $html = $page.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $page.Dispose()
    $tokenMatch = [regex]::Match($html, "name='__RequestVerificationToken' value='([^']+)'")
    if (-not $tokenMatch.Success) { throw 'Login page did not provide an antiforgery token.' }
    $token = $tokenMatch.Groups[1].Value

    $badCsrf = Invoke-LoginPost -Token 'invalid-token'
    if ([int]$badCsrf.StatusCode -ne 400) { throw "Expected invalid antiforgery token to return 400, got $([int]$badCsrf.StatusCode)." }
    $badCsrf.Dispose()

    $validLogin = Invoke-LoginPost -Token $token -Password 'temporary-smoke-password'
    if ([int]$validLogin.StatusCode -ne 302) { throw "Expected valid credentials to redirect with 302, got $([int]$validLogin.StatusCode)." }
    $validLogin.Dispose()
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $adminHtml = $adminPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $decodedAdminHtml = [Net.WebUtility]::HtmlDecode($adminHtml)
    if ([int]$adminPage.StatusCode -ne 200 -or $adminHtml -notmatch 'auth\.login_success' -or $decodedAdminHtml -notmatch '内测数据（UTC）' -or $decodedAdminHtml -notmatch '次日留存' -or $decodedAdminHtml -notmatch '捞后回复率' -or $decodedAdminHtml -notmatch '通知后查看轨迹') {
        $auditSection = [regex]::Match($adminHtml, '<section><h2>最近管理操作.*?</section>', [System.Text.RegularExpressions.RegexOptions]::Singleline).Value
        throw "Successful login was not authenticated or audited (status=$([int]$adminPage.StatusCode), audit=$auditSection)."
    }
    $adminPage.Dispose()
    $page = $client.GetAsync("$baseUrl/admin/login").GetAwaiter().GetResult()
    $html = $page.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $page.Dispose()
    $tokenMatch = [regex]::Match($html, "name='__RequestVerificationToken' value='([^']+)'")
    if (-not $tokenMatch.Success) { throw 'Authenticated login page did not provide a fresh antiforgery token.' }
    $token = $tokenMatch.Groups[1].Value

    $codes = @()
    for ($i = 0; $i -lt 8; $i++) {
        $response = Invoke-LoginPost -Token $token
        $codes += [int]$response.StatusCode
        $response.Dispose()
    }
    if (($codes | Where-Object { $_ -eq 401 }).Count -ne 8) { throw "Expected eight invalid-credential responses to be 401, got: $($codes -join ',')." }
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $adminHtml = $adminPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if ([int]$adminPage.StatusCode -ne 200 -or $adminHtml -notmatch 'auth\.login_failed') { throw 'Failed login events were not recorded in the admin audit view.' }
    $adminPage.Dispose()

    $limited = Invoke-LoginPost -Token $token
    if ([int]$limited.StatusCode -ne 429) { throw "Expected the next request to be limited with 429, got $([int]$limited.StatusCode)." }
    $limited.Dispose()

    Stop-SmokeApi
    $page = Start-SmokeApi
    $page.Dispose()
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    if ([int]$adminPage.StatusCode -ne 200) { throw 'Authenticated cookie did not survive API restart with the persisted key ring.' }
    $adminPage.Dispose()
    $afterRestart = Invoke-LoginPost -Token $token
    if ([int]$afterRestart.StatusCode -ne 429) { throw "Expected persisted limit to remain 429 after restart, got $([int]$afterRestart.StatusCode)." }
    $afterRestart.Dispose()

Write-Output 'Admin API smoke passed: health probes ready, template routes absent, anonymous admin access rejected, analytics dashboard rendered, login success/failure audited, CSRF rejected, threshold returned 429, cookie and limits survived API restart.'
}
finally {
    Stop-SmokeApi
    if ($null -ne $client) { $client.Dispose() }
    if ($null -ne $handler) { $handler.Dispose() }
    if ($null -ne $anonymousClient) { $anonymousClient.Dispose() }
    if ($null -ne $anonymousHandler) { $anonymousHandler.Dispose() }
    foreach ($name in $environmentNames) {
        [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process')
    }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
