param([string] $ApiDll = (Join-Path $PSScriptRoot '..\src\Api\bin\Release\net10.0\Api.dll'))

$ErrorActionPreference = 'Stop'

$apiDll = (Resolve-Path -LiteralPath $ApiDll).Path
if (-not (Test-Path -LiteralPath $apiDll)) {
    throw 'Build the solution in Release configuration before running this smoke test.'
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('drift-admin-login-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$listener = [System.Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$baseUrl = "http://127.0.0.1:$port"

$environmentNames = @(
    'ASPNETCORE_URLS', 'ASPNETCORE_ENVIRONMENT', 'Kestrel__Endpoints__Public__Url', 'Database__Path', 'Telegram__BotToken', 'AdminWeb__KeyRingPath',
    'AdminWeb__Username', 'AdminWeb__Password', 'AdminWeb__PasswordHash', 'AdminWeb__AllowedRemoteIps__0', 'AdminWeb__TrustedProxyIps__0',
    'AdminWeb__Turnstile__Enabled', 'AdminWeb__Turnstile__SiteKey', 'AdminWeb__Turnstile__SecretKey', 'AdminWeb__Turnstile__Hostname',
    'BlindExchange__Enabled', 'BlindExchange__ManualReviewOperationsConfirmed', 'BlindExchange__ParticipantPortalUrl', 'BlindExchange__WebReviewerTelegramUserId', 'BlindExchange__WebReviewerUsername', 'Moderation__AdminUserIds__0'
)
$environmentNames += @(Get-ChildItem Env: | Where-Object {
    $_.Name -match '^(AdminWeb__|BlindExchange__|Moderation__|Database__|Kestrel__)|^(ASPNETCORE_(URLS|HTTP_PORTS|HTTPS_PORTS|ENVIRONMENT)|DOTNET_ENVIRONMENT|URLS|HTTP_PORTS|HTTPS_PORTS)$'
} | ForEach-Object Name)
$environmentNames = @($environmentNames | Select-Object -Unique)
$oldEnvironment = @{}
foreach ($name in $environmentNames) { $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }

# Start from a known configuration even when the caller has production settings.
foreach ($name in $environmentNames) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }

$env:ASPNETCORE_URLS = $baseUrl
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:Telegram__BotToken = '123456:TEST'
$env:Database__Path = Join-Path $root 'data/smoke.db'
$env:AdminWeb__KeyRingPath = Join-Path $root 'keys'
$env:AdminWeb__Username = 'smoke-admin'
$smokePassword = 'temporary-smoke-password'
$smokeSalt = [Text.Encoding]::UTF8.GetBytes('smoke-test-salt-16')
$smokeHash = [Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2($smokePassword, $smokeSalt, 200000, [Security.Cryptography.HashAlgorithmName]::SHA256, 32)
$env:AdminWeb__PasswordHash = 'pbkdf2-sha256$200000${0}${1}' -f [Convert]::ToBase64String($smokeSalt), [Convert]::ToBase64String($smokeHash)
$env:AdminWeb__Password = ''
$env:AdminWeb__AllowedRemoteIps__0 = '127.0.0.1'
$env:AdminWeb__NetworkOnlyApproved = 'true'
$env:Moderation__AdminUserIds__0 = '900'

$server = $null
$client = $null
$handler = $null
$anonymousClient = $null
$anonymousHandler = $null
$logIndex = 0
$smokePassed = $false

function Start-SmokeApi([bool] $ExpectAdminDenied = $false) {
    $script:logIndex++
    $lastError = $null
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $script:server = Start-Process dotnet -ArgumentList $script:apiDll -WorkingDirectory (Split-Path $script:apiDll -Parent) `
        @windowOptions -PassThru `
        -RedirectStandardOutput (Join-Path $script:root "stdout-$script:logIndex.log") `
        -RedirectStandardError (Join-Path $script:root "stderr-$script:logIndex.log")

    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($script:server.HasExited) { throw "API exited before becoming ready (exit $($script:server.ExitCode)); inspect stderr-$script:logIndex.log in the retained diagnostics directory." }
        try {
            $response = $script:client.GetAsync("$script:baseUrl/admin/login").GetAwaiter().GetResult()
            if ($ExpectAdminDenied -and [int]$response.StatusCode -eq 403) { return $response }
            if ($response.IsSuccessStatusCode) {
                foreach ($path in @('/health/live', '/health/ready')) {
                    $health = $script:client.GetAsync("$script:baseUrl$path").GetAwaiter().GetResult()
                    if (-not $health.IsSuccessStatusCode) { throw "$path returned $([int]$health.StatusCode)." }
                    if ($path -eq '/health/ready') {
                        $healthBody = $health.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
                        if ($healthBody.status -ne 'ready' -or $null -eq $healthBody.pendingOutboxDeliveries) {
                            throw '/health/ready did not return the outbox backlog metric.'
                        }
                    }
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
                $blindPreview = $script:anonymousClient.GetAsync("$script:baseUrl/admin/blind-photo/$([guid]::NewGuid())/123").GetAwaiter().GetResult()
                if ([int]$blindPreview.StatusCode -ne 302) { throw "Unauthenticated blind photo preview returned $([int]$blindPreview.StatusCode), expected 302." }
                $blindPreview.Dispose()
                foreach ($path in @('/admin/accounts/change', '/admin/bottle/delete', '/admin/report/review', '/admin/photo/resolve', '/admin/message-report/resolve', '/admin/feedback/resolve', '/admin/user/ban', '/admin/user/unban', '/admin/blind/invite', '/admin/blind/revoke', '/admin/blind/review', '/admin/blind/reset', '/admin/blind/upload-resolve', '/admin/blind/notice-requeue', '/admin/story-notice/requeue', '/admin/logout')) {
                    $emptyForm = [System.Net.Http.FormUrlEncodedContent]::new([System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new())
                    $protectedAction = $script:anonymousClient.PostAsync("$script:baseUrl$path", $emptyForm).GetAwaiter().GetResult()
                    if ([int]$protectedAction.StatusCode -ne 302) { throw "Unauthenticated $path returned $([int]$protectedAction.StatusCode), expected 302." }
                    $protectedAction.Dispose(); $emptyForm.Dispose()
                }
                return $response
            }
            $response.Dispose()
        }
        catch { $lastError = $_; Start-Sleep -Milliseconds 250 }
        Start-Sleep -Milliseconds 100
    }
    throw "API did not become ready. Last probe error: $lastError"
}

function Stop-SmokeApi {
    if ($null -ne $script:server -and -not $script:server.HasExited) {
        Stop-Process -Id $script:server.Id -Force
        $script:server.WaitForExit()
    }
    $script:server = $null
}

function Invoke-LoginPost([string]$Token, [string]$Password = 'wrong-password', [string]$Username = 'smoke-admin') {
    $fields = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new()
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('__RequestVerificationToken', $Token))
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('username', $Username))
    $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('password', $Password))
    $content = [System.Net.Http.FormUrlEncodedContent]::new($fields)
    try { return $script:client.PostAsync("$script:baseUrl/admin/login", $content).GetAwaiter().GetResult() }
    finally { $content.Dispose() }
}

try {
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $env:AdminWeb__AllowedRemoteIps__0 = '198.51.100.10'
    $env:Moderation__AdminUserIds__0 = '0'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $missingModerator = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
        @windowOptions -PassThru -RedirectStandardOutput (Join-Path $root 'moderator-out.log') `
        -RedirectStandardError (Join-Path $root 'moderator-err.log')
    if (-not $missingModerator.WaitForExit(15000)) {
        Stop-Process -Id $missingModerator.Id -Force
        $missingModerator.WaitForExit()
        throw 'Production accepted an invalid moderator ID.'
    }
    if ($missingModerator.ExitCode -eq 0 -or (Get-Content (Join-Path $root 'moderator-err.log') -Raw) -notmatch 'Production requires at least one valid Moderation') {
        throw 'Production did not reject the invalid moderator ID as expected.'
    }
    $missingModerator.Dispose()
    $env:Moderation__AdminUserIds__0 = '900'
    function Assert-ListenerRejected([string] $name) {
        $out = Join-Path $root "listener-$name-out.log"
        $err = Join-Path $root "listener-$name-err.log"
        $windowOptions = @{}
        if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
        $process = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
            @windowOptions -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
        try {
            if (-not $process.WaitForExit(15000)) {
                $process.Kill($true)
                $process.WaitForExit()
                throw 'Production accepted an unsafe listener.'
            }
            if ($process.ExitCode -eq 0 -or (Get-Content $err -Raw) -notmatch 'Production admin API') {
                throw 'Production did not reject an unsafe listener as expected.'
            }
        }
        finally { $process.Dispose() }
    }
    $env:ASPNETCORE_URLS = 'http://0.0.0.0:5080'
    Assert-ListenerRejected 'public'
    $env:ASPNETCORE_URLS = $baseUrl
    $env:Kestrel__Endpoints__Public__Url = 'http://0.0.0.0:5080'
    Assert-ListenerRejected 'endpoint'
    Remove-Item Env:Kestrel__Endpoints__Public__Url
    $privateKeyPath = $env:AdminWeb__KeyRingPath
    $env:AdminWeb__KeyRingPath = Join-Path $root 'data/keys'
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $unsafeStorage = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
        @windowOptions -PassThru -RedirectStandardOutput (Join-Path $root 'storage-out.log') `
        -RedirectStandardError (Join-Path $root 'storage-err.log')
    if (-not $unsafeStorage.WaitForExit(15000)) {
        Stop-Process -Id $unsafeStorage.Id -Force
        $unsafeStorage.WaitForExit()
        throw 'Production accepted a key ring inside the shared database directory.'
    }
    if ($unsafeStorage.ExitCode -eq 0 -or (Get-Content (Join-Path $root 'storage-err.log') -Raw) -notmatch 'key ring must be outside') {
        throw 'Production did not reject unsafe key ring placement as expected.'
    }
    $unsafeStorage.Dispose()
    $env:AdminWeb__KeyRingPath = $privateKeyPath
    # Production must reject malformed hashes before opening its listener.
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $env:AdminWeb__PasswordHash = 'invalid-hash'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $invalidConfig = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
        @windowOptions -PassThru -RedirectStandardOutput (Join-Path $root 'invalid-out.log') `
        -RedirectStandardError (Join-Path $root 'invalid-err.log')
    if (-not $invalidConfig.WaitForExit(15000)) {
        Stop-Process -Id $invalidConfig.Id -Force
        $invalidConfig.WaitForExit()
        throw 'Production accepted an invalid password hash.'
    }
    if ($invalidConfig.ExitCode -eq 0 -or (Get-Content (Join-Path $root 'invalid-err.log') -Raw) -notmatch 'Invalid bootstrap administrator') {
        throw 'Production did not reject the malformed password hash as expected.'
    }
    $invalidConfig.Dispose()
    # Enabling blind exchange without staffed review must fail before serving requests.
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:BlindExchange__Enabled = 'true'
    $env:BlindExchange__ManualReviewOperationsConfirmed = 'false'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $unsafeConfig = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) `
        @windowOptions -PassThru -RedirectStandardOutput (Join-Path $root 'blind-out.log') `
        -RedirectStandardError (Join-Path $root 'blind-err.log')
    if (-not $unsafeConfig.WaitForExit(15000)) {
        Stop-Process -Id $unsafeConfig.Id -Force
        $unsafeConfig.WaitForExit()
        throw 'API accepted blind exchange without review readiness.'
    }
    if ($unsafeConfig.ExitCode -eq 0 -or (Get-Content (Join-Path $root 'blind-err.log') -Raw) -notmatch 'requires confirmed manual review') {
        throw 'API did not reject unsafe blind exchange configuration as expected.'
    }
    $unsafeConfig.Dispose()
    $env:BlindExchange__Enabled = 'false'
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:AdminWeb__AllowedRemoteIps__0 = '127.0.0.1'
    $env:AdminWeb__PasswordHash = 'pbkdf2-sha256$200000${0}${1}' -f [Convert]::ToBase64String($smokeSalt), [Convert]::ToBase64String($smokeHash)
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.CookieContainer = [System.Net.CookieContainer]::new()
    $handler.AllowAutoRedirect = $false
    $client = [System.Net.Http.HttpClient]::new($handler)
    $anonymousHandler = [System.Net.Http.HttpClientHandler]::new()
    $anonymousHandler.AllowAutoRedirect = $false
    $anonymousClient = [System.Net.Http.HttpClient]::new($anonymousHandler)

    $page = Start-SmokeApi
    if (-not $page.Headers.CacheControl.NoStore -or $page.Headers.Pragma.ToString() -notmatch 'no-cache') { throw 'Admin login page did not disable browser caching.' }
    $csp = ($page.Headers.GetValues('Content-Security-Policy') -join ';')
    if ($csp -notmatch "default-src 'none'" -or $csp -notmatch "frame-ancestors 'none'" -or
        ($page.Headers.GetValues('X-Frame-Options') -join '') -ne 'DENY' -or
        ($page.Headers.GetValues('X-Content-Type-Options') -join '') -ne 'nosniff') {
        throw 'Admin security headers missing or unsafe.'
    }
    $spoofedForward = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/admin/login")
    $spoofedForward.Headers.Add('X-Forwarded-For', '203.0.113.123')
    try {
        $forwardResponse = $client.SendAsync($spoofedForward).GetAwaiter().GetResult()
        if ([int]$forwardResponse.StatusCode -ne 200) { throw "Untrusted X-Forwarded-For changed allowlist decision (status=$([int]$forwardResponse.StatusCode))." }
        $forwardResponse.Dispose()
    }
    finally { $spoofedForward.Dispose() }
    $logMarker = 'sensitive-query-' + [guid]::NewGuid().ToString('N')
    $probe = $client.GetAsync("$baseUrl/admin/login?private=$logMarker").GetAwaiter().GetResult()
    if ([int]$probe.StatusCode -ne 200) { throw 'Privacy log probe failed.' }
    $probe.Dispose()
    Stop-SmokeApi
    foreach ($log in @("stdout-$logIndex.log", "stderr-$logIndex.log")) {
        if ((Get-Content -LiteralPath (Join-Path $root $log) -Raw) -match [regex]::Escape($logMarker)) {
            throw 'Sensitive request query was written to application logs.'
        }
    }
    $env:AdminWeb__TrustedProxyIps__0 = '127.0.0.1'
    $env:AdminWeb__AllowedRemoteIps__0 = '203.0.113.123'
    $directDenied = Start-SmokeApi -ExpectAdminDenied $true
    $directDenied.Dispose()
    $trustedForward = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/admin/login")
    $trustedForward.Headers.Add('X-Forwarded-For', '203.0.113.123')
    try {
        $trustedResponse = $client.SendAsync($trustedForward).GetAwaiter().GetResult()
        if ([int]$trustedResponse.StatusCode -ne 200) { throw "Configured trusted proxy was not honored (status=$([int]$trustedResponse.StatusCode))." }
        $trustedResponse.Dispose()
    }
    finally { $trustedForward.Dispose() }
    Stop-SmokeApi
    Remove-Item Env:AdminWeb__TrustedProxyIps__0 -ErrorAction SilentlyContinue
    $env:AdminWeb__AllowedRemoteIps__0 = '127.0.0.1'
    $page = Start-SmokeApi
    $html = $page.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $page.Dispose()
    $tokenMatch = [regex]::Match($html, "name='__RequestVerificationToken' value='([^']+)'")
    if (-not $tokenMatch.Success) { throw 'Login page did not provide an antiforgery token.' }
    $token = $tokenMatch.Groups[1].Value

    foreach ($chunked in @($false, $true)) {
        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/admin/login")
        $request.Content = [System.Net.Http.StringContent]::new(('x' * 20000), [Text.Encoding]::UTF8, 'application/x-www-form-urlencoded')
        if ($chunked) {
            $request.Content.Headers.ContentLength = $null
            $request.Headers.TransferEncodingChunked = $true
        }
        try {
            $response = $client.SendAsync($request).GetAwaiter().GetResult()
            try {
                if ([int]$response.StatusCode -notin @(400, 413)) { throw "Oversized login body returned $([int]$response.StatusCode)." }
            } finally { $response.Dispose() }
        } finally { $request.Dispose() }
    }

    $badCsrf = Invoke-LoginPost -Token 'invalid-token'
    if ([int]$badCsrf.StatusCode -ne 400) { throw "Expected invalid antiforgery token to return 400, got $([int]$badCsrf.StatusCode)." }
    $badCsrf.Dispose()

    $validLogin = Invoke-LoginPost -Token $token -Password $smokePassword
    if ([int]$validLogin.StatusCode -ne 302) { throw "Expected valid credentials to redirect with 302, got $([int]$validLogin.StatusCode)." }
    $validLogin.Dispose()
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $adminHtml = $adminPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $decodedAdminHtml = [Net.WebUtility]::HtmlDecode($adminHtml)
    if ([regex]::Matches($decodedAdminHtml, '7 日深夜时段互动占比').Count -ne 1) {
        throw 'Admin dashboard must show the night-window interaction metric exactly once.'
    }
    if ([int]$adminPage.StatusCode -ne 200 -or -not $adminPage.Headers.CacheControl.NoStore -or $adminHtml -notmatch 'auth\.login_success' -or $decodedAdminHtml -notmatch '内测数据（UTC）' -or $decodedAdminHtml -notmatch '次日留存' -or $decodedAdminHtml -notmatch '捞后回复率' -or $decodedAdminHtml -notmatch '通知后查看轨迹' -or $decodedAdminHtml -notmatch '匿名消息举报') {
        $auditSection = [regex]::Match($adminHtml, '<section><h2>最近管理操作.*?</section>', [System.Text.RegularExpressions.RegexOptions]::Singleline).Value
        throw "Successful login was not authenticated or audited (status=$([int]$adminPage.StatusCode), audit=$auditSection)."
    }
    $adminPage.Dispose()
    foreach ($chunked in @($false, $true)) {
        $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$baseUrl/admin/accounts/change")
        $request.Content = [System.Net.Http.StringContent]::new(('x' * 12000), [Text.Encoding]::UTF8, 'application/x-www-form-urlencoded')
        if ($chunked) {
            $request.Content.Headers.ContentLength = $null
            $request.Headers.TransferEncodingChunked = $true
        }
        try {
            try {
                $response = $client.SendAsync($request).GetAwaiter().GetResult()
            } catch {
                # Kestrel may close the connection before the client finishes either body.
                $cause = $_.Exception
                while ($null -ne $cause -and $cause -isnot [System.Net.Http.HttpRequestException]) {
                    $cause = $cause.InnerException
                }
                if ($cause -isnot [System.Net.Http.HttpRequestException] -or
                    $cause.HttpRequestError -notin @('ConnectionError', 'ResponseEnded')) { throw }
                $health = $anonymousClient.GetAsync("$baseUrl/health/live").GetAwaiter().GetResult()
                try {
                    if (-not $health.IsSuccessStatusCode) { throw 'API unavailable after rejecting oversized request.' }
                } finally { $health.Dispose() }
                continue
            }
            try {
                if ([int]$response.StatusCode -notin @(400, 413)) { throw "Oversized account request returned $([int]$response.StatusCode)." }
            } finally { $response.Dispose() }
        } finally { $request.Dispose() }
    }
    $earlyAccountToken = [Net.WebUtility]::HtmlDecode([regex]::Match($adminHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value)
    function Invoke-StoryRequeue([System.Net.Http.HttpClient] $Http, [string] $Csrf, [string] $Password, [string] $Id, [string] $Kind = 'story') {
        $fields = [System.Collections.Generic.Dictionary[string,string]]::new()
        $fields.Add('__RequestVerificationToken', $Csrf)
        $fields.Add('currentPassword', $Password)
        $fields.Add('id', $Id)
        $fields.Add('action', 'requeue')
        $body = [System.Net.Http.FormUrlEncodedContent]::new($fields)
        try { return $Http.PostAsync("$baseUrl/admin/$Kind-notice/requeue", $body).GetAwaiter().GetResult() }
        finally { $body.Dispose() }
    }
    foreach ($attempt in @(
        @{ Csrf = 'invalid'; Password = $smokePassword; Id = '1'; Expected = 400 },
        @{ Csrf = $earlyAccountToken; Password = 'wrong-password'; Id = '1'; Expected = 400 },
        @{ Csrf = $earlyAccountToken; Password = $smokePassword; Id = '999999'; Expected = 409 }
    )) {
        $response = Invoke-StoryRequeue $client $attempt.Csrf $attempt.Password $attempt.Id
        try {
            if ([int]$response.StatusCode -ne $attempt.Expected) { throw "Story requeue returned $([int]$response.StatusCode), expected $($attempt.Expected)." }
        } finally { $response.Dispose() }
    }
    foreach ($attempt in @(
        @{ Csrf = 'invalid'; Password = $smokePassword; Expected = 400 },
        @{ Csrf = $earlyAccountToken; Password = 'wrong-password'; Expected = 400 },
        @{ Csrf = $earlyAccountToken; Password = $smokePassword; Expected = 409 }
    )) {
        $response = Invoke-StoryRequeue $client $attempt.Csrf $attempt.Password '999999' 'feedback'
        try {
            if ([int]$response.StatusCode -ne $attempt.Expected) { throw "Feedback requeue returned $([int]$response.StatusCode), expected $($attempt.Expected)." }
        } finally { $response.Dispose() }
    }
    function Change-SmokeAccount([string]$Action, [string]$Username, [string]$Password = '') {
        $fields = [System.Collections.Generic.Dictionary[string,string]]::new()
        $fields.Add('__RequestVerificationToken', $earlyAccountToken)
        $fields.Add('action', $Action); $fields.Add('username', $Username); $fields.Add('password', $Password)
        $fields.Add('currentPassword', $smokePassword)
        $body = [System.Net.Http.FormUrlEncodedContent]::new($fields)
        try { return $client.PostAsync("$baseUrl/admin/accounts/change", $body).GetAwaiter().GetResult() }
        finally { $body.Dispose() }
    }
    $lastAdmin = Change-SmokeAccount 'disable' 'smoke-admin'
    if ([int]$lastAdmin.StatusCode -ne 400) { throw 'Last-admin protection failed.' }
    $lastAdmin.Dispose()
    $createdEarly = Change-SmokeAccount 'create' 'second-admin' 'second-admin-test-password'
    if ([int]$createdEarly.StatusCode -ne 302) { throw 'Second admin creation failed.' }
    $createdEarly.Dispose()
    $secondHandler = [System.Net.Http.HttpClientHandler]::new()
    $secondHandler.CookieContainer = [System.Net.CookieContainer]::new()
    $secondHandler.AllowAutoRedirect = $false
    $secondClient = [System.Net.Http.HttpClient]::new($secondHandler)
    try {
        $secondPage = $secondClient.GetAsync("$baseUrl/admin/login").GetAwaiter().GetResult()
        $secondHtml = $secondPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $secondPage.Dispose()
        $secondToken = [Net.WebUtility]::HtmlDecode([regex]::Match($secondHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value)
        $secondFields = [System.Collections.Generic.Dictionary[string,string]]::new()
        $secondFields.Add('__RequestVerificationToken', $secondToken)
        $secondFields.Add('username', 'second-admin'); $secondFields.Add('password', 'second-admin-test-password')
        $secondBody = [System.Net.Http.FormUrlEncodedContent]::new($secondFields)
        try { $secondLogin = $secondClient.PostAsync("$baseUrl/admin/login", $secondBody).GetAwaiter().GetResult() }
        finally { $secondBody.Dispose() }
        if ([int]$secondLogin.StatusCode -ne 302) { throw 'Second admin login failed.' }
        $secondLogin.Dispose()
        $secondPage = $secondClient.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
        if ([int]$secondPage.StatusCode -ne 200) { throw 'Second admin session was not authenticated.' }
        $secondPage.Dispose()
        $crossStory = Invoke-StoryRequeue $secondClient $earlyAccountToken 'second-admin-test-password' '1'
        try {
            if ([int]$crossStory.StatusCode -ne 400) { throw "Cross-session story requeue returned $([int]$crossStory.StatusCode), expected 400." }
        } finally { $crossStory.Dispose() }
        $crossFeedback = Invoke-StoryRequeue $secondClient $earlyAccountToken 'second-admin-test-password' '1' 'feedback'
        try {
            if ([int]$crossFeedback.StatusCode -ne 400) { throw 'Feedback requeue accepted a cross-session CSRF token.' }
        } finally { $crossFeedback.Dispose() }
        $crossSessionFields = [System.Collections.Generic.Dictionary[string,string]]::new()
        $crossSessionFields.Add('__RequestVerificationToken', $earlyAccountToken)
        $crossSessionFields.Add('action', 'create'); $crossSessionFields.Add('username', 'cross-session-admin')
        $crossSessionFields.Add('password', 'cross-session-test-password')
        $crossSessionFields.Add('currentPassword', 'second-admin-test-password')
        $crossSessionBody = [System.Net.Http.FormUrlEncodedContent]::new($crossSessionFields)
        try {
            $crossSession = $secondClient.PostAsync("$baseUrl/admin/accounts/change", $crossSessionBody).GetAwaiter().GetResult()
            try {
                if ([int]$crossSession.StatusCode -ne 400) { throw 'Cross-session CSRF token was accepted.' }
            } finally { $crossSession.Dispose() }
        } finally { $crossSessionBody.Dispose() }
        foreach ($action in @('disable', 'enable')) {
            $change = Change-SmokeAccount $action 'second-admin'
            if ([int]$change.StatusCode -ne 302) { throw "Second admin $action failed." }
            $change.Dispose()
            $oldSession = $secondClient.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
            if ([int]$oldSession.StatusCode -ne 302) { throw "Old session survived $action." }
            $oldSession.Dispose()
        }
    }
    finally { $secondClient.Dispose(); $secondHandler.Dispose() }
    $pagedPage = $client.GetAsync("$baseUrl/admin?reportPage=2&messagePage=2&photoPage=2&feedbackPage=2&q=sample").GetAwaiter().GetResult()
    try {
        $pagedHtml = [Net.WebUtility]::HtmlDecode($pagedPage.Content.ReadAsStringAsync().GetAwaiter().GetResult())
        if ([int]$pagedPage.StatusCode -ne 200) { throw 'Paged admin page failed.' }
        foreach ($key in @('reportPage', 'messagePage', 'photoPage', 'feedbackPage')) {
            $link = [regex]::Matches($pagedHtml, "href='([^']+)'" ) | Where-Object {
                $_.Groups[1].Value -match "(?:\?|&)$key=1(?:&|$)" -and
                $_.Groups[1].Value -match 'q=sample(?:&|$)'
            }
            if (-not $link) { throw "Missing previous-page link preserving search for $key." }
        }
    }
    finally { $pagedPage.Dispose() }
    foreach ($path in @('/admin/blind/invite', '/admin/blind/revoke', '/admin/blind/review', '/admin/blind/reset', '/admin/blind/upload-resolve', '/admin/blind/copy-cleaned', '/admin/risk-alert/requeue')) {
        $invalidBlindAction = [System.Net.Http.FormUrlEncodedContent]::new([System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new())
        try {
            $response = $client.PostAsync("$baseUrl$path", $invalidBlindAction).GetAwaiter().GetResult()
            if ([int]$response.StatusCode -ne 400) { throw "Authenticated $path without CSRF token returned $([int]$response.StatusCode), expected 400." }
            $response.Dispose()
        }
        finally { $invalidBlindAction.Dispose() }
    }
    $page = $client.GetAsync("$baseUrl/admin/login").GetAwaiter().GetResult()
    $html = $page.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $page.Dispose()
    $tokenMatch = [regex]::Match($html, "name='__RequestVerificationToken' value='([^']+)'")
    if (-not $tokenMatch.Success) { throw 'Authenticated login page did not provide a fresh antiforgery token.' }
    $token = $tokenMatch.Groups[1].Value
    foreach ($password in @('wrong-password', 'temporary-smoke-password')) {
        $fields = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new()
        $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('__RequestVerificationToken', $token))
        $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('currentPassword', $password))
        $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('kind', 'bottle'))
        $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('action', 'requeue'))
        $fields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('id', '999999'))
        foreach ($path in @('/admin/risk-alert/requeue', '/admin/conversation-notice/requeue')) {
            $body = [System.Net.Http.FormUrlEncodedContent]::new($fields)
            try {
                $response = $client.PostAsync("$baseUrl$path", $body).GetAwaiter().GetResult()
                try {
                    $expected = if ($password -eq 'wrong-password') { 400 } else { 409 }
                    if ([int]$response.StatusCode -ne $expected) { throw "$path returned $([int]$response.StatusCode), expected $expected." }
                }
                finally { $response.Dispose() }
            }
            finally { $body.Dispose() }
        }
    }

    $blindFields = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new()
    $blindFields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('__RequestVerificationToken', $token))
    $blindFields.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('currentPassword', $smokePassword))
    $blindForm = [System.Net.Http.FormUrlEncodedContent]::new($blindFields)
    try {
        $blindResponse = $client.PostAsync("$baseUrl/admin/blind/review", $blindForm).GetAwaiter().GetResult()
        try {
            if ([int]$blindResponse.StatusCode -ne 409) { throw "Disabled blind review returned $([int]$blindResponse.StatusCode), expected 409." }
        }
        finally { $blindResponse.Dispose() }
    }
    finally { $blindForm.Dispose() }

    $codes = @()
    # The chunked oversized request reaches the IP limiter before the body is rejected.
    for ($i = 0; $i -lt 6; $i++) {
        $response = Invoke-LoginPost -Token $token -Username "unknown-smoke-$i"
        $codes += [int]$response.StatusCode
        $response.Dispose()
    }
    if (($codes | Where-Object { $_ -eq 401 }).Count -ne 6) { throw "Expected six invalid-credential responses to be 401, got: $($codes -join ',')." }
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $adminHtml = $adminPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if ([int]$adminPage.StatusCode -ne 200 -or $adminHtml -notmatch 'auth\.login_failed') { throw 'Failed login events were not recorded in the admin audit view.' }
    $adminPage.Dispose()

    $limited = Invoke-LoginPost -Token $token -Username 'unknown-smoke-next'
    if ([int]$limited.StatusCode -ne 429) { throw "Expected the next request to be limited with 429, got $([int]$limited.StatusCode)." }
    $limited.Dispose()

    Stop-SmokeApi
    $page = Start-SmokeApi
    $page.Dispose()
    $adminPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    if ([int]$adminPage.StatusCode -ne 200) { throw 'Authenticated cookie did not survive API restart with the persisted key ring.' }
    $adminPage.Dispose()
    $afterRestart = Invoke-LoginPost -Token $token -Username 'unknown-smoke-next'
    if ([int]$afterRestart.StatusCode -ne 429) { throw "Expected persisted limit to remain 429 after restart, got $([int]$afterRestart.StatusCode)." }
    $afterRestart.Dispose()

    $accountPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $accountHtml = $accountPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $accountPage.Dispose()
    $accountToken = [Net.WebUtility]::HtmlDecode([regex]::Match($accountHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value)
    function Invoke-AccountChange([string]$Action, [string]$Username, [string]$Password = '', [string]$CurrentPassword = 'temporary-smoke-password') {
        $fields = [System.Collections.Generic.Dictionary[string,string]]::new()
        $fields.Add('__RequestVerificationToken', $accountToken)
        $fields.Add('action', $Action); $fields.Add('username', $Username); $fields.Add('password', $Password)
        $fields.Add('currentPassword', $CurrentPassword)
        $body = [System.Net.Http.FormUrlEncodedContent]::new($fields)
        try { return $client.PostAsync("$baseUrl/admin/accounts/change", $body).GetAwaiter().GetResult() }
        finally { $body.Dispose() }
    }
    $reauth = Invoke-AccountChange 'create' 'unauthorized-admin' 'unauthorized-password' 'wrong-password'
    if ([int]$reauth.StatusCode -ne 400) { throw 'Account change accepted an incorrect current password.' }
    $reauth.Dispose()
    $disabled = Invoke-AccountChange 'disable' 'second-admin'
    if ([int]$disabled.StatusCode -ne 302) { throw 'Admin disable failed.' }
    $disabled.Dispose()
    $enabled = Invoke-AccountChange 'enable' 'second-admin'
    if ([int]$enabled.StatusCode -ne 302) { throw 'Admin enable failed.' }
    $enabled.Dispose()
    $reset = Invoke-AccountChange 'reset' 'smoke-admin' 'rotated-smoke-password'
    if ([int]$reset.StatusCode -ne 302) { throw 'Admin reset failed.' }
    $reset.Dispose()
    $revoked = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    if ([int]$revoked.StatusCode -ne 302) { throw 'Password reset did not revoke the previous admin cookie.' }
    $revoked.Dispose()
    Stop-SmokeApi
    $env:AdminWeb__PasswordHash = 'pbkdf2-sha256$200000${0}${1}' -f [Convert]::ToBase64String($smokeSalt), [Convert]::ToBase64String([Security.Cryptography.Rfc2898DeriveBytes]::Pbkdf2('rotated-smoke-password', $smokeSalt, 200000, [Security.Cryptography.HashAlgorithmName]::SHA256, 32))
    $page = Start-SmokeApi
    $page.Dispose()
    $revoked = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    if ([int]$revoked.StatusCode -ne 302) { throw 'Revoked cookie became valid after restart.' }
    $revoked.Dispose()
    Stop-SmokeApi
    $env:AdminWeb__AllowedRemoteIps__0 = '203.0.113.123'
    $deniedPage = Start-SmokeApi -ExpectAdminDenied $true
    if ([int]$deniedPage.StatusCode -ne 403) { throw "Expected an IP outside the admin allowlist to receive 403, got $([int]$deniedPage.StatusCode)." }
    $deniedPage.Dispose()
    Stop-SmokeApi
    $env:AdminWeb__AllowedRemoteIps__0 = '127.0.0.1'
    $env:Database__Path = Join-Path $root 'challenge-data/challenge.db'
    $env:AdminWeb__Turnstile__Enabled = 'true'
    $env:AdminWeb__Turnstile__SiteKey = 'smoke-site'
    $env:AdminWeb__Turnstile__SecretKey = 'smoke-secret'
    $env:AdminWeb__Turnstile__Hostname = 'admin.example.com'
    $challengePage = Start-SmokeApi
    $challengeHtml = $challengePage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $challengePage.Dispose()
    if ($challengeHtml -notmatch 'cf-turnstile' -or $challengeHtml -match 'smoke-secret') { throw 'Challenge widget missing or secret exposed.' }
    $challengeToken = [regex]::Match($challengeHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value
    $challengeLogin = Invoke-LoginPost -Token $challengeToken -Password 'rotated-smoke-password'
    if ([int]$challengeLogin.StatusCode -ne 401) { throw 'Login without challenge token was not rejected.' }
    $challengeLogin.Dispose()
    $challengeAdmin = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    if ([int]$challengeAdmin.StatusCode -ne 302) { throw 'Challenge bypass created an authenticated session.' }
    $challengeAdmin.Dispose()

    Stop-SmokeApi
    $env:ASPNETCORE_ENVIRONMENT = 'Production'
    $env:AdminWeb__TrustedProxyIps__0 = '127.0.0.1'
    $env:AdminWeb__AllowedRemoteIps__0 = '198.51.100.10'
    $env:AdminWeb__Turnstile__Enabled = 'false'
    $env:AdminWeb__NetworkOnlyApproved = 'false'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $server = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) @windowOptions -PassThru `
        -RedirectStandardOutput (Join-Path $root 'decision-out.log') -RedirectStandardError (Join-Path $root 'decision-err.log')
    if (-not $server.WaitForExit(15000)) { throw 'API started without an approved production challenge policy.' }
    if ($server.ExitCode -eq 0) { throw 'Missing production challenge policy did not fail startup.' }
    Stop-SmokeApi
    $env:AdminWeb__NetworkOnlyApproved = 'true'
    # Production requests arrive through the trusted TLS terminator.
    $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/admin/login")
    $request.Headers.Add('X-Forwarded-Proto', 'https')
    $request.Headers.Add('X-Forwarded-For', '198.51.100.10')
    $request.Headers.Host = 'admin.example.com'
    $windowOptions = @{}
    if ($IsWindows) { $windowOptions.WindowStyle = 'Hidden' }
    $server = Start-Process dotnet -ArgumentList $apiDll -WorkingDirectory (Split-Path $apiDll -Parent) @windowOptions -PassThru `
        -RedirectStandardOutput (Join-Path $root 'proxy-out.log') -RedirectStandardError (Join-Path $root 'proxy-err.log')
    $proxyResponse = $null
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($server.HasExited) { throw 'Production proxy smoke API exited.' }
        try {
            $proxyResponse = $anonymousClient.SendAsync($request).GetAwaiter().GetResult()
            break
        } catch {
            $request.Dispose()
            $request = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Get, "$baseUrl/admin/login")
            $request.Headers.Add('X-Forwarded-Proto', 'https')
            $request.Headers.Add('X-Forwarded-For', '198.51.100.10')
            $request.Headers.Host = 'admin.example.com'
            Start-Sleep -Milliseconds 250
        }
    }
    if ($null -eq $proxyResponse -or [int]$proxyResponse.StatusCode -ne 200 -or
        ($proxyResponse.Headers.GetValues('Strict-Transport-Security') -join '') -notmatch 'max-age=15552000') {
        throw 'Trusted HTTPS proxy did not produce a successful HSTS response.'
    }
    $proxyResponse.Dispose()
    $request.Dispose()
    foreach ($path in @('/health/live', '/health/ready')) {
        $probe = $anonymousClient.GetAsync("$baseUrl$path").GetAwaiter().GetResult()
        try {
            if ([int]$probe.StatusCode -ne 200) { throw "Production loopback $path returned $([int]$probe.StatusCode)." }
        } finally { $probe.Dispose() }
    }
    $plain = $anonymousClient.GetAsync("$baseUrl/admin/login").GetAwaiter().GetResult()
    if ([int]$plain.StatusCode -ne 403) { throw 'Direct production HTTP without a client forwarding address was not denied.' }
    $plain.Dispose()

    Stop-SmokeApi
    # Exercise enabled review gates against an isolated database, without Telegram.
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:AdminWeb__AllowedRemoteIps__0 = '127.0.0.1'
    $env:Database__Path = Join-Path $root 'blind-enabled.db'
    Remove-Item Env:AdminWeb__TrustedProxyIps__0 -ErrorAction SilentlyContinue
    # Seed the bound reviewer before enabling the startup readiness gate.
    $seedPage = Start-SmokeApi
    $seedHtml = $seedPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $seedPage.Dispose()
    $seedToken = [regex]::Match($seedHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value
    $seedLogin = Invoke-LoginPost -Token $seedToken -Password 'rotated-smoke-password'
    if ([int]$seedLogin.StatusCode -ne 302) { throw 'Reviewer fixture login failed.' }
    $seedLogin.Dispose()
    $seedPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $seedHtml = $seedPage.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $seedPage.Dispose()
    $seedFields = [System.Collections.Generic.Dictionary[string,string]]::new()
    $seedFields.Add('__RequestVerificationToken', [Net.WebUtility]::HtmlDecode([regex]::Match($seedHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value))
    $seedFields.Add('action', 'create'); $seedFields.Add('username', 'another-reviewer')
    $seedFields.Add('password', 'reviewer-test-password'); $seedFields.Add('currentPassword', 'rotated-smoke-password')
    $seedBody = [System.Net.Http.FormUrlEncodedContent]::new($seedFields)
    try { $seedResult = $client.PostAsync("$baseUrl/admin/accounts/change", $seedBody).GetAwaiter().GetResult() }
    finally { $seedBody.Dispose() }
    if ([int]$seedResult.StatusCode -ne 302) { throw 'Reviewer fixture creation failed.' }
    $seedResult.Dispose()
    Stop-SmokeApi
    $env:BlindExchange__Enabled = 'true'
    $env:BlindExchange__ManualReviewOperationsConfirmed = 'true'
    $env:BlindExchange__ParticipantPortalUrl = 'https://exchange.driftbottle.org/exchange'
    $env:BlindExchange__WebReviewerTelegramUserId = '900'
    $env:BlindExchange__WebReviewerUsername = 'another-reviewer'
    $env:Moderation__AdminUserIds__0 = '900'
    $page = Start-SmokeApi
    $enabledHtml = $page.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $page.Dispose()
    $enabledToken = [regex]::Match($enabledHtml, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value
    $enabledLogin = Invoke-LoginPost -Token $enabledToken -Password 'rotated-smoke-password'
    if ([int]$enabledLogin.StatusCode -ne 302) { throw 'Enabled blind smoke login failed.' }
    $enabledLogin.Dispose()
    $enabledPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $enabledBody = [Net.WebUtility]::HtmlDecode($enabledPage.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    $enabledPage.Dispose()
    if ($enabledBody -notmatch '邀请制，最多 50 人' -or $enabledBody -notmatch '/admin/blind/invite') {
        throw 'Enabled blind administration was not rendered.'
    }
    $enabledToken = [regex]::Match($enabledBody, "name='__RequestVerificationToken' value='([^']+)'").Groups[1].Value
    function Test-BlindPost([string] $Path, [hashtable] $Fields, [int] $Expected) {
        $pairs = [System.Collections.Generic.List[System.Collections.Generic.KeyValuePair[string,string]]]::new()
        $pairs.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('__RequestVerificationToken', $script:enabledToken))
        foreach ($key in $Fields.Keys) {
            $pairs.Add([System.Collections.Generic.KeyValuePair[string,string]]::new($key, [string]$Fields[$key]))
        }
        if (-not $Fields.ContainsKey('currentPassword')) {
            $pairs.Add([System.Collections.Generic.KeyValuePair[string,string]]::new('currentPassword', 'rotated-smoke-password'))
        }
        $form = [System.Net.Http.FormUrlEncodedContent]::new($pairs)
        try {
            $result = $client.PostAsync("$baseUrl$Path", $form).GetAwaiter().GetResult()
            try {
                if ($Expected -eq -1) { return [int]$result.StatusCode }
                if ([int]$result.StatusCode -ne $Expected) { throw "$Path returned $([int]$result.StatusCode), expected $Expected." }
            } finally { $result.Dispose() }
        } finally { $form.Dispose() }
    }
    $missingId = [guid]::NewGuid().ToString()
    foreach ($path in @('story-report/resolve', 'user/ban')) {
        Test-BlindPost "/admin/$path" @{ currentPassword = 'wrong-password' } 400
    }
    Test-BlindPost '/admin/bottle/delete' @{ id = $missingId } 409
    Test-BlindPost '/admin/message-report/resolve' @{ id = '999999'; deleteMessage = 'false' } 409
    Test-BlindPost '/admin/feedback/resolve' @{ id = '999999' } 409
    Test-BlindPost '/admin/blind/review' @{ exchangeId = $missingId; userId = '101'; approve = 'true'; safetyConfirmed = 'own-photo-v2' } 403
    $preview = $client.GetAsync("$baseUrl/admin/blind-photo/$missingId/101").GetAwaiter().GetResult()
    try {
        if ([int]$preview.StatusCode -ne 404) { throw 'Unbound admin could access blind photo preview.' }
    } finally { $preview.Dispose() }
    Stop-SmokeApi
    $env:BlindExchange__WebReviewerUsername = 'smoke-admin'
    $page = Start-SmokeApi
    $page.Dispose()
    Test-BlindPost '/admin/blind/review' @{ exchangeId = $missingId; userId = '101'; approve = 'true' } 400
    Test-BlindPost '/admin/blind/review' @{ exchangeId = $missingId; userId = '101'; approve = 'true'; safetyConfirmed = 'own-photo-v2' } 400
    Test-BlindPost '/admin/blind/review' @{ exchangeId = $missingId; userId = '101'; approve = 'true'; ordinary = 'yes'; own = 'yes'; adult = 'yes'; consent = 'yes' } 400
    Test-BlindPost '/admin/blind/reset' @{ exchangeId = $missingId } 400
    Test-BlindPost '/admin/blind/reset' @{ exchangeId = $missingId; deliveryChecked = 'yes' } 409
    Test-BlindPost '/admin/blind/notice-requeue' @{ kind = 'pair'; id = '999999' } 400
    Test-BlindPost '/admin/blind/notice-requeue' @{ kind = 'pair'; id = '999999'; action = 'dismiss'; currentPassword = 'rotated-smoke-password' } 409
    Test-BlindPost '/admin/blind/notice-requeue' @{ kind = 'portal'; id = '999999'; action = 'dismiss' } 400
    Test-BlindPost '/admin/story-notice/requeue' @{ id = '999999'; action = 'dismiss'; currentPassword = 'rotated-smoke-password' } 409
    Test-BlindPost '/admin/feedback-notice/requeue' @{ id = '999999'; action = 'dismiss'; currentPassword = 'rotated-smoke-password' } 409
    Test-BlindPost '/admin/activity-notice/recover' @{ id = '999999'; action = 'dismiss'; currentPassword = '' } 400
    Test-BlindPost '/admin/activity-notice/recover' @{ id = '999999'; action = 'dismiss'; currentPassword = 'rotated-smoke-password' } 409
    foreach ($path in @('invite', 'review')) {
        Test-BlindPost "/admin/blind/$path" @{ currentPassword = 'wrong-password' } 400
    }
    Test-BlindPost '/admin/blind/invite' @{ userId = '900' } 400
    Test-BlindPost '/admin/blind/invite' @{ userId = '101' } 302
    Test-BlindPost '/admin/blind/invite' @{ userId = '101' } 400
    Test-BlindPost '/admin/blind/revoke' @{ userId = '101' } 302
    Test-BlindPost '/admin/blind/revoke' @{ userId = '101' } 400
    # All reauthentication routes share the same per-account attempt budget.
    $limited = $false
    for ($attempt = 0; $attempt -lt 31; $attempt++) {
        $status = Test-BlindPost '/admin/accounts/change' @{ action = 'disable'; username = 'missing'; currentPassword = 'incorrect' } -1
        if ($status -eq 429) { $limited = $true; break }
        if ($status -ne 400) { throw "Unexpected reauthentication status $status." }
    }
    if (-not $limited) { throw 'Shared reauthentication limit was not reached.' }
    Test-BlindPost '/admin/risk-alert/requeue' @{ id = '999999'; currentPassword = 'rotated-smoke-password' } 429
    Test-BlindPost '/admin/blind/upload-resolve' @{ id = '999999'; checked = 'yes' } 429
    Test-BlindPost '/admin/blind/upload-resolve' @{ id = '999999' } 429
    # Both preview routes consume the same account budget even for missing records.
    for ($attempt = 0; $attempt -lt 61; $attempt++) {
        $path = if ($attempt % 2 -eq 0) { "/admin/photo/$missingId" } else { "/admin/blind-photo/$missingId/101" }
        $preview = $client.GetAsync("$baseUrl$path").GetAwaiter().GetResult()
        try {
            $expected = if ($attempt -eq 60) { 429 } else { 404 }
            if ([int]$preview.StatusCode -ne $expected) { throw "Preview returned $([int]$preview.StatusCode), expected $expected." }
        } finally { $preview.Dispose() }
    }
    Stop-SmokeApi
    $page = Start-SmokeApi
    $page.Dispose()
    $persistedPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $persistedBody = [Net.WebUtility]::HtmlDecode($persistedPage.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    $persistedPage.Dispose()
    if ($persistedBody -notmatch '邀请用户 101（已撤销）' -or $persistedBody -notmatch 'blind\.invite\.revoke') {
        throw 'Blind invitation revocation or audit did not persist across API restart.'
    }
    Stop-SmokeApi
    $env:BlindExchange__Enabled = 'false'
    $page = Start-SmokeApi
    $page.Dispose()
    $disabledPage = $client.GetAsync("$baseUrl/admin").GetAwaiter().GetResult()
    $disabledBody = [Net.WebUtility]::HtmlDecode($disabledPage.Content.ReadAsStringAsync().GetAwaiter().GetResult())
    $disabledPage.Dispose()
    if ($disabledBody -notmatch '邀请用户 101（已撤销）') { throw 'Disabled blind exchange hid existing invitation status.' }

Write-Output 'Admin API smoke passed: health, IP allowlist, authentication, story requeue authorization and CSRF, analytics, audit, rate limits and restart checks.'
$smokePassed = $true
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
    if ($smokePassed) { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
    else { Write-Output "Smoke diagnostics retained at $root" }
}
