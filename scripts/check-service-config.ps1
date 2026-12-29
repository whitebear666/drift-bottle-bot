param(
    [Parameter(Mandatory)][string]$BotEnv,
    [Parameter(Mandatory)][string]$ApiEnv,
    [string]$BackupEnv,
    [string]$AlertsEnv
)

$ErrorActionPreference = 'Stop'

function Read-ServiceEnv([string]$Path) {
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match '^\s*(#|$)') { continue }
        if ($line -notmatch '^([A-Za-z_][A-Za-z0-9_]*)=(.*)$') { throw 'Unsupported environment file syntax.' }
        $name = $Matches[1]
        $value = $Matches[2].Trim()
        if ($name -match '^(?:DOTNET_|ASPNETCORE_)(?:BlindExchange|Moderation|Database|Telegram|AdminWeb|Analytics)__') {
            throw "Application settings must not use host prefixes: $name"
        }
        if ($name -match '^(DOTNET_ENVIRONMENT|ASPNETCORE_ENVIRONMENT|ASPNETCORE_URLS)$' -and $name -cne $name.ToUpperInvariant()) {
            throw "Host environment key must use uppercase: $name"
        }
        if ($values.ContainsKey($name)) { throw "Duplicate environment key: $name" }
        if ($value.StartsWith('"') -or $value.StartsWith("'")) {
            if ($value.Length -lt 2 -or $value[-1] -ne $value[0]) { throw "Invalid quoted value for $name" }
            $value = $value.Substring(1, $value.Length - 2)
        }
        $values[$name] = $value
    }
    return $values
}

function Require-Value($Values, [string]$Name) {
    if (-not $Values.ContainsKey($Name) -or [string]::IsNullOrWhiteSpace($Values[$Name]) -or $Values[$Name] -like 'replace-with-*') {
        throw "Missing or placeholder setting: $Name"
    }
}

function Read-Flag($Values, [string]$Name) {
    if (-not $Values.ContainsKey($Name)) { return $false }
    $flag = $false
    if (-not [bool]::TryParse($Values[$Name], [ref]$flag)) { throw "Invalid boolean setting: $Name" }
    return $flag
}

function Test-Within([string]$Directory, [string]$Path) {
    $relative = [IO.Path]::GetRelativePath($Directory, $Path)
    return $relative -eq '.' -or (-not [IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and
        -not $relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar) -and
        -not $relative.StartsWith('..' + [IO.Path]::AltDirectorySeparatorChar))
}

function Assert-UnlinkedPath([string]$Path) {
    # The final path may not exist yet; inspect every existing ancestor.
    $current = [IO.Path]::GetFullPath($Path)
    while (-not [string]::IsNullOrEmpty($current)) {
        try {
            if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Production storage paths must not contain symbolic links or junctions.'
            }
        }
        catch [IO.FileNotFoundException] { }
        catch [IO.DirectoryNotFoundException] { }
        $current = [IO.Path]::GetDirectoryName($current)
    }
}

$bot = Read-ServiceEnv $BotEnv
$api = Read-ServiceEnv $ApiEnv
if (-not [string]::IsNullOrWhiteSpace($AlertsEnv)) {
    $alerts = Read-ServiceEnv $AlertsEnv
    Require-Value $alerts 'ALERT_WEBHOOK_URL'
    $webhook = $null
    if (-not [Uri]::TryCreate($alerts['ALERT_WEBHOOK_URL'], [UriKind]::Absolute, [ref]$webhook) -or
        $webhook.Scheme -cne 'https' -or $webhook.UserInfo -or $webhook.Fragment -or
        $webhook.DnsSafeHost.TrimEnd('.') -match '(^|\.)example(?:\.(com|org|net))?$|(^|\.)invalid$' -or
        [string]::IsNullOrWhiteSpace($webhook.Host)) {
        throw 'Alert webhook must be a real HTTPS endpoint without user information or fragments.'
    }
}
if (-not [string]::IsNullOrWhiteSpace($api['Analytics__NotificationRolloutDateUtc'])) {
    $date = [DateOnly]::MinValue
    if (-not [DateOnly]::TryParseExact($api['Analytics__NotificationRolloutDateUtc'], 'yyyy-MM-dd',
        [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$date) -or
        $date -gt [DateOnly]::FromDateTime([DateTime]::UtcNow)) {
        throw 'Notification rollout date must be a past or current UTC date (yyyy-MM-dd).'
    }
}
if ($api.ContainsKey('ASPNETCORE_URLS') -and $api['ASPNETCORE_URLS'] -cne 'http://127.0.0.1:5080') {
    throw 'API listener must match the loopback reverse proxy endpoint.'
}
if (@($api.Keys | Where-Object { $_ -match '^(?:(?:ASPNETCORE|DOTNET)_)?Kestrel__' }).Count -gt 0) {
    throw 'Kestrel environment overrides are not supported by the production proxy template.'
}
if (@($api.Keys | Where-Object { $_ -match '^(?:(?:ASPNETCORE|DOTNET)_)?(?:HTTP_PORTS|HTTPS_PORTS|URLS)$' -and $_ -ne 'ASPNETCORE_URLS' }).Count -gt 0) {
    throw 'Alternate API listener settings are not supported by the production proxy template.'
}
if ($bot['DOTNET_ENVIRONMENT'] -cne 'Production' -or $api['ASPNETCORE_ENVIRONMENT'] -cne 'Production') {
    throw 'Both services must explicitly select Production in their environment files.'
}
if (($bot.ContainsKey('ASPNETCORE_ENVIRONMENT') -and $bot['ASPNETCORE_ENVIRONMENT'] -cne 'Production') -or
    ($api.ContainsKey('DOTNET_ENVIRONMENT') -and $api['DOTNET_ENVIRONMENT'] -cne 'Production')) {
    throw 'Conflicting environment settings.'
}
function Read-ModeratorIds($Values) {
    $ids = @($Values.Keys | Where-Object { $_ -match '^Moderation__AdminUserIds__\d+$' } | ForEach-Object {
        $id = 0L
        if (-not [long]::TryParse($Values[$_], [ref]$id) -or $id -le 0) { throw 'Invalid moderator ID.' }
        $id
    } | Sort-Object -Unique)
    if ($ids.Count -eq 0) { throw 'At least one moderator is required for risk alerts.' }
    return $ids
}
$botAdmins = @(Read-ModeratorIds $bot)
$apiAdmins = @(Read-ModeratorIds $api)
if (($botAdmins -join ',') -cne ($apiAdmins -join ',')) { throw 'Bot and API moderator IDs differ.' }
$turnstileEnabled = Read-Flag $api 'AdminWeb__Turnstile__Enabled'
$networkOnlyApproved = Read-Flag $api 'AdminWeb__NetworkOnlyApproved'
if (-not $turnstileEnabled -and -not $networkOnlyApproved) {
    throw 'Production admin requires Turnstile or explicit network-only approval.'
}
if ($turnstileEnabled) {
    Require-Value $api 'AdminWeb__Turnstile__SiteKey'
    Require-Value $api 'AdminWeb__Turnstile__SecretKey'
    Require-Value $api 'AdminWeb__Turnstile__Hostname'
    if ([Uri]::CheckHostName($api['AdminWeb__Turnstile__Hostname']) -eq [UriHostNameType]::Unknown) {
        throw 'Invalid Turnstile hostname.'
    }
}
foreach ($settings in @($bot, $api)) {
    Require-Value $settings 'Database__Path'
    Require-Value $settings 'Telegram__BotToken'
    if (-not [IO.Path]::IsPathFullyQualified($settings['Database__Path'])) { throw 'Database path must be absolute.' }
}
if ($bot['Database__Path'] -cne $api['Database__Path']) { throw 'Bot and API database paths differ.' }
if ($bot['Telegram__BotToken'] -cne $api['Telegram__BotToken']) { throw 'Bot and API Telegram credentials differ.' }
if (-not [string]::IsNullOrWhiteSpace($BackupEnv)) {
    $backup = Read-ServiceEnv $BackupEnv
    foreach ($name in @('DATABASE_PATH', 'KEYRING_PATH', 'BACKUP_DIR', 'BACKUP_PASSPHRASE_FILE', 'ADMIN_API_DLL')) {
        Require-Value $backup $name
        if (-not [IO.Path]::IsPathFullyQualified($backup[$name])) { throw "Backup path must be absolute: $name" }
        Assert-UnlinkedPath $backup[$name]
    }
    if ($backup['DATABASE_PATH'] -cne $api['Database__Path'] -or
        $backup['KEYRING_PATH'] -cne $api['AdminWeb__KeyRingPath']) {
        throw 'Backup database and key ring must match the API configuration.'
    }
    if ($backup['BACKUP_REQUIRE_MOUNT'] -cne 'true') { throw 'Production backup requires a mounted destination.' }
    $retention = 0
    if (-not [int]::TryParse($backup['BACKUP_RETENTION_DAYS'], [ref]$retention) -or $retention -lt 1 -or $retention -gt 3650) {
        throw 'Invalid backup retention.'
    }
    $destination = [IO.Path]::GetFullPath($backup['BACKUP_DIR'])
    $dataDirectory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($backup['DATABASE_PATH']))
    $keyDirectory = [IO.Path]::GetFullPath($backup['KEYRING_PATH'])
    foreach ($liveDirectory in @($dataDirectory, $keyDirectory)) {
        if ((Test-Within $liveDirectory $destination) -or (Test-Within $destination $liveDirectory)) {
            throw 'Backup destination must be separate from live data and key ring directories.'
        }
    }
    foreach ($name in @('DATABASE_PATH', 'KEYRING_PATH', 'BACKUP_PASSPHRASE_FILE', 'ADMIN_API_DLL')) {
        if (Test-Within $destination ([IO.Path]::GetFullPath($backup[$name]))) {
            throw "Backup destination must not contain $name."
        }
    }
}
if ($api['ASPNETCORE_ENVIRONMENT'] -eq 'Production' -or $bot['DOTNET_ENVIRONMENT'] -eq 'Production') {
    Require-Value $api 'AdminWeb__Username'
    if ($api['AdminWeb__Username'] -cnotmatch '^[A-Za-z0-9_.-]{3,48}$') {
        throw 'Invalid production admin username; use 3-48 ASCII letters, digits, dots, underscores or hyphens.'
    }
    Require-Value $api 'AdminWeb__PasswordHash'
    Require-Value $api 'AdminWeb__KeyRingPath'
    Require-Value $api 'AdminWeb__AllowedRemoteIps__0'
    if (-not [IO.Path]::IsPathFullyQualified($api['AdminWeb__KeyRingPath'])) { throw 'Key ring path must be absolute.' }
    $dbPath = [IO.Path]::GetFullPath($api['Database__Path'])
    $keyPath = [IO.Path]::GetFullPath($api['AdminWeb__KeyRingPath'])
    Assert-UnlinkedPath $dbPath
    Assert-UnlinkedPath $keyPath
    if ((Test-Within ([IO.Path]::GetDirectoryName($dbPath)) $keyPath) -or (Test-Within $keyPath $dbPath)) {
        throw 'Key ring must be outside the shared database directory.'
    }
    $parts = $api['AdminWeb__PasswordHash'].Split('$')
    $iterations = 0
    try {
        if ($api['AdminWeb__PasswordHash'].Length -gt 1024 -or $parts.Count -ne 4 -or $parts[0] -cne 'pbkdf2-sha256' -or
            -not [int]::TryParse($parts[1], [ref]$iterations) -or $iterations -lt 200000 -or $iterations -gt 2000000 -or
            [Convert]::FromBase64String($parts[2]).Length -notin (16..64) -or [Convert]::FromBase64String($parts[3]).Length -ne 32) {
            throw 'Invalid hash'
        }
    } catch { throw 'Invalid production admin password hash.' }
    foreach ($name in $api.Keys | Where-Object { $_ -match '^AdminWeb__(AllowedRemoteIps|TrustedProxyIps)__\d+$' }) {
        $ip = $null
        if (-not [Net.IPAddress]::TryParse($api[$name], [ref]$ip)) {
            throw "Invalid production IP setting: $name"
        }
    }
    $proxyAddresses = @($api.Keys | Where-Object { $_ -match '^AdminWeb__TrustedProxyIps__\d+$' } | ForEach-Object {
        ([Net.IPAddress]::Parse($api[$_])).MapToIPv6().ToString()
    })
    foreach ($name in $api.Keys | Where-Object { $_ -match '^AdminWeb__AllowedRemoteIps__\d+$' }) {
        $ip = [Net.IPAddress]::Parse($api[$name]).MapToIPv6()
        if ([Net.IPAddress]::IsLoopback($ip) -or
            ($ip.IsIPv4MappedToIPv6 -and [Net.IPAddress]::IsLoopback($ip.MapToIPv4())) -or
            $ip.Equals([Net.IPAddress]::IPv6Any) -or $ip.Equals([Net.IPAddress]::Any.MapToIPv6()) -or
            $proxyAddresses -contains $ip.ToString()) {
            throw 'Admin allowlist must contain client addresses, not loopback, wildcard or trusted proxy addresses.'
        }
    }
}
$enabled = Read-Flag $bot 'BlindExchange__Enabled'
if ($enabled -ne (Read-Flag $api 'BlindExchange__Enabled')) { throw 'Bot and API blind exchange switches differ.' }
foreach ($settings in @($bot, $api)) {
    $null = Read-Flag $settings 'BlindExchange__ManualReviewOperationsConfirmed'
}
foreach ($settings in @($bot, $api)) {
    $reviewerId = $settings['BlindExchange__WebReviewerTelegramUserId']
    $reviewerName = $settings['BlindExchange__WebReviewerUsername']
    $reviewer = 0L
    if (-not [string]::IsNullOrWhiteSpace($reviewerId) -and
        (-not [long]::TryParse($reviewerId, [ref]$reviewer) -or $reviewer -lt 0)) {
        throw 'Invalid web blind reviewer ID.'
    }
    if ($reviewer -ne 0 -or -not [string]::IsNullOrWhiteSpace($reviewerName)) {
        if ($reviewer -le 0 -or $apiAdmins -notcontains $reviewer -or
            [string]::IsNullOrWhiteSpace($reviewerName) -or $reviewerName -cnotmatch '^[A-Za-z0-9_.-]{3,48}$') {
            throw 'Web blind reviewer requires a valid bound username and configured moderator ID.'
        }
    }
}
if ($enabled) {
    $botReviewerId = $bot['BlindExchange__WebReviewerTelegramUserId']
    $apiReviewerId = $api['BlindExchange__WebReviewerTelegramUserId']
    if ([string]::IsNullOrWhiteSpace($botReviewerId)) { $botReviewerId = '0' }
    if ([string]::IsNullOrWhiteSpace($apiReviewerId)) { $apiReviewerId = '0' }
    if ($botReviewerId -cne $apiReviewerId -or
        [string]$bot['BlindExchange__WebReviewerUsername'] -cne [string]$api['BlindExchange__WebReviewerUsername']) {
        throw 'Bot and API web blind reviewer bindings differ.'
    }
}
if ($enabled) {
    foreach ($settings in @($bot, $api)) {
        if (-not (Read-Flag $settings 'BlindExchange__ManualReviewOperationsConfirmed')) { throw 'Blind exchange requires review readiness on both services.' }
        Require-Value $settings 'BlindExchange__ParticipantPortalUrl'
        $portal = $null
        if (-not [Uri]::TryCreate($settings['BlindExchange__ParticipantPortalUrl'], [UriKind]::Absolute, [ref]$portal) -or
            $portal.Scheme -cne 'https' -or $portal.UserInfo -or $portal.Query -or $portal.Fragment -or $portal.AbsolutePath -cne '/exchange' -or
            $portal.HostNameType -ne [UriHostNameType]::Dns -or $portal.DnsSafeHost.TrimEnd('.') -notmatch '\.' -or
            $portal.DnsSafeHost.TrimEnd('.') -match '(^|\.)(localhost|local|test|invalid|example|example\.(com|org|net))$') {
            throw 'Blind exchange requires an HTTPS participant portal URL ending in /exchange.'
        }
        $admins = @($settings.Keys | Where-Object { $_ -match '^Moderation__AdminUserIds__\d+$' } | Sort-Object | ForEach-Object { $settings[$_] })
        if ($admins.Count -eq 0 -or @($admins | Where-Object { $_ -notmatch '^[1-9]\d*$' }).Count -gt 0) { throw 'Blind exchange requires valid moderator IDs on both services.' }
    }
    if ($bot['BlindExchange__ParticipantPortalUrl'] -cne $api['BlindExchange__ParticipantPortalUrl']) {
        throw 'Bot and API participant portal URLs differ.'
    }
}
Write-Output 'Service configuration preflight passed. No credentials were printed.'
