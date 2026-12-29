$ErrorActionPreference = 'Stop'
$dir = Join-Path ([IO.Path]::GetTempPath()) ('drift-config-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $dir | Out-Null
try {
    $bot = Join-Path $dir 'bot.env'
    $api = Join-Path $dir 'api.env'
    $db = Join-Path $dir 'data/test.db'
    $keys = Join-Path $dir 'admin/keys'
    $valid = "DOTNET_ENVIRONMENT=Production`nASPNETCORE_ENVIRONMENT=Production`nDatabase__Path=$db`nTelegram__BotToken=test-secret`nBlindExchange__Enabled=true`nBlindExchange__ManualReviewOperationsConfirmed=true`nBlindExchange__ParticipantPortalUrl=https://exchange.driftbottle.org/exchange`nModeration__AdminUserIds__0=123`n"
    # Use a complete production API fixture for all preflight checks.
    $salt = [Convert]::ToBase64String([byte[]]::new(16))
    $hash = [Convert]::ToBase64String([byte[]]::new(32))
    $credentials = "AdminWeb__Username=admin`nAdminWeb__PasswordHash=pbkdf2-sha256`$200000`$$salt`$$hash`nAdminWeb__KeyRingPath=$keys`nAdminWeb__AllowedRemoteIps__0=192.0.2.1`nAdminWeb__TrustedProxyIps__0=127.0.0.1`n"
    $valid = $valid + $credentials + "AdminWeb__NetworkOnlyApproved=true`n"
    [IO.File]::WriteAllText($bot, $valid)
    [IO.File]::WriteAllText($api, $valid)
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    $alerts = Join-Path $dir 'alerts.env'
    [IO.File]::WriteAllText($alerts, "ALERT_WEBHOOK_URL=https://alerts.test-host.net/notify?token=test`n")
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api -AlertsEnv $alerts
    foreach ($url in @('', 'http://alerts.test-host.net/notify', 'https://replace-with-alert-receiver.example/endpoint',
        'https://example.com/notify', 'https://user@alerts.test-host.net/notify', 'https://alerts.test-host.net/notify#fragment')) {
        [IO.File]::WriteAllText($alerts, "ALERT_WEBHOOK_URL=$url`n")
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api -AlertsEnv $alerts | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid alert webhook was accepted.' }
    }
    $backup = Join-Path $dir 'backup.env'
    $destination = Join-Path $dir 'offsite'
    $pass = Join-Path $dir 'private/pass'
    $dll = Join-Path $dir 'app/Api.dll'
    $backupValid = "DATABASE_PATH=$db`nKEYRING_PATH=$keys`nBACKUP_DIR=$destination`nBACKUP_PASSPHRASE_FILE=$pass`nADMIN_API_DLL=$dll`nBACKUP_REQUIRE_MOUNT=true`nBACKUP_RETENTION_DAYS=30`n"
    [IO.File]::WriteAllText($backup, $backupValid)
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api -BackupEnv $backup
    foreach ($invalidBackup in @(
        $backupValid.Replace("DATABASE_PATH=$db", "DATABASE_PATH=$db.other"),
        $backupValid.Replace("KEYRING_PATH=$keys", "KEYRING_PATH=$keys.other"),
        $backupValid.Replace('BACKUP_REQUIRE_MOUNT=true', 'BACKUP_REQUIRE_MOUNT=false'),
        $backupValid.Replace('BACKUP_RETENTION_DAYS=30', 'BACKUP_RETENTION_DAYS=0'),
        $backupValid.Replace("BACKUP_DIR=$destination", "BACKUP_DIR=$(Join-Path ([IO.Path]::GetDirectoryName($db)) 'backups')"),
        $backupValid.Replace("BACKUP_DIR=$destination", "BACKUP_DIR=$(Join-Path $keys 'backups')"),
        $backupValid.Replace("BACKUP_PASSPHRASE_FILE=$pass", "BACKUP_PASSPHRASE_FILE=$(Join-Path $destination 'pass')"),
        $backupValid.Replace("ADMIN_API_DLL=$dll", 'ADMIN_API_DLL=relative')
    )) {
        [IO.File]::WriteAllText($backup, $invalidBackup)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api -BackupEnv $backup | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid backup configuration was accepted.' }
    }
    [IO.File]::WriteAllText($bot, $valid.Replace('DOTNET_ENVIRONMENT=Production', 'DOTNET_ENVIRONMENT=Development'))
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Non-production bot environment was accepted.' }
    [IO.File]::WriteAllText($bot, $valid)
    $plainBot = $valid.Replace('BlindExchange__Enabled=true', 'BlindExchange__Enabled=false')
    [IO.File]::WriteAllText($bot, $plainBot)
    [IO.File]::WriteAllText($api, $plainBot.Replace('=123', '=456'))
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Mismatched moderators were accepted with blind exchange disabled.' }
    [IO.File]::WriteAllText($bot, $plainBot)
    foreach ($binding in @(
        "BlindExchange__WebReviewerUsername=reviewer`n",
        "BlindExchange__WebReviewerTelegramUserId=123`n",
        "BlindExchange__WebReviewerTelegramUserId=456`nBlindExchange__WebReviewerUsername=reviewer`n",
        "BlindExchange__WebReviewerTelegramUserId=invalid`n",
        "BlindExchange__WebReviewerTelegramUserId=123`nBlindExchange__WebReviewerUsername=bad name`n"
    )) {
        [IO.File]::WriteAllText($api, $plainBot + $binding)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid reviewer binding was accepted with blind exchange disabled.' }
    }
    [IO.File]::WriteAllText($api, $plainBot + "BlindExchange__WebReviewerTelegramUserId=123`nBlindExchange__WebReviewerUsername=reviewer`n")
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    foreach ($binding in @(
        "BlindExchange__WebReviewerUsername=reviewer`n",
        "BlindExchange__WebReviewerTelegramUserId=456`nBlindExchange__WebReviewerUsername=reviewer`n",
        "BlindExchange__WebReviewerTelegramUserId=invalid`n"
    )) {
        [IO.File]::WriteAllText($bot, $plainBot + $binding)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid bot reviewer binding was accepted.' }
    }
    [IO.File]::WriteAllText($bot, $plainBot)
    [IO.File]::WriteAllText($bot, $valid)
    foreach ($invalid in @(
        $valid.Replace('AdminWeb__NetworkOnlyApproved=true', 'AdminWeb__NetworkOnlyApproved=false'),
        $valid.Replace('test-secret', 'different-secret'),
        $valid.Replace('Enabled=true', 'Enabled=false'),
        $valid.Replace('Confirmed=true', 'Confirmed=false'),
        $valid.Replace('BlindExchange__ParticipantPortalUrl=https://exchange.driftbottle.org/exchange', ''),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'http://exchange.driftbottle.org/exchange'),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'https://exchange.example.com/exchange'),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'https://127.0.0.1/exchange'),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'https://exchange.driftbottle.org/other'),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'https://exchange.driftbottle.org/exchange?x=1'),
        $valid.Replace('https://exchange.driftbottle.org/exchange', 'https://other.example.com/exchange'),
        $valid.Replace('=123', '=456'),
        $valid.Replace('ASPNETCORE_ENVIRONMENT=Production', 'ASPNETCORE_ENVIRONMENT=Development'),
        $valid.Replace('Moderation__AdminUserIds__0=123', 'Moderation__AdminUserIds__0=0'),
        $valid.Replace('Moderation__AdminUserIds__0=123', ''),
        $valid.Replace($db, ($db + '.other'))
    )) {
        [IO.File]::WriteAllText($api, $invalid)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Inconsistent configuration was accepted.' }
    }
    [IO.File]::WriteAllText($api, $valid + "BlindExchange__WebReviewerTelegramUserId=123`nBlindExchange__WebReviewerUsername=reviewer`n")
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Mismatched production reviewer bindings were accepted.' }
    [IO.File]::WriteAllText($bot, $valid + "BlindExchange__WebReviewerTelegramUserId=123`nBlindExchange__WebReviewerUsername=reviewer`n")
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    [IO.File]::WriteAllText($bot, $valid)
    [IO.File]::WriteAllText($api, $valid + "BlindExchange__WebReviewerTelegramUserId=456`n")
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Unbound web reviewer was accepted.' }
    [IO.File]::WriteAllText($api, $valid + "BlindExchange__WebReviewerTelegramUserId=123`n")
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Reviewer without a bound username was accepted.' }
    foreach ($binding in @(
        "BlindExchange__WebReviewerUsername=reviewer`n",
        "BlindExchange__WebReviewerTelegramUserId=123`nBlindExchange__WebReviewerUsername=bad name`n",
        "BlindExchange__WebReviewerTelegramUserId=456`nBlindExchange__WebReviewerUsername=reviewer`n"
    )) {
        [IO.File]::WriteAllText($api, $valid + $binding)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid web reviewer binding was accepted.' }
    }
    $production = $valid
    [IO.File]::WriteAllText($api, $production + "Analytics__NotificationRolloutDateUtc=2020-01-01`n")
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    foreach ($date in @('2026-02-30', '01/01/2020', '9999-12-31')) {
        [IO.File]::WriteAllText($api, $production + "Analytics__NotificationRolloutDateUtc=$date`n")
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid notification rollout date was accepted.' }
    }
    [IO.File]::WriteAllText($bot, $valid)
    [IO.File]::WriteAllText($api, $production)
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    foreach ($invalid in @(
        $production.Replace('pbkdf2-sha256', 'plaintext'),
        $production.Replace('AdminWeb__Username=admin', 'AdminWeb__Username=ab'),
        $production.Replace('AdminWeb__Username=admin', 'AdminWeb__Username=admin user'),
        $production.Replace('ASPNETCORE_ENVIRONMENT', 'aspnetcore_environment'),
        ($production + "aspnetcore_environment=Production`n"),
        ($production + "Database__Path=$db`n"),
        $production.Replace($hash, [Convert]::ToBase64String([byte[]]::new(33))),
        $production.Replace('192.0.2.1', 'replace-with-vpn-egress-ip'),
        $production.Replace('192.0.2.1', '127.0.0.1'),
        $production.Replace('192.0.2.1', '::1'),
        $production.Replace('192.0.2.1', '0.0.0.0'),
        $production.Replace('192.0.2.1', '::ffff:127.0.0.2'),
        ($production + "AdminWeb__TrustedProxyIps__1=192.0.2.1`n"),
        $production.Replace('127.0.0.1', 'invalid-ip'),
        ($production + "ASPNETCORE_URLS=http://0.0.0.0:5080`n"),
        ($production + "Kestrel__Endpoints__Public__Url=http://0.0.0.0:5080`n"),
        ($production + "ASPNETCORE_HTTP_PORTS=5080`n"),
        ($production + "URLS=http://0.0.0.0:5080`n"),
        ($production + "ASPNETCORE_BlindExchange__Enabled=false`n"),
        ($production + "DOTNET_Telegram__BotToken=other-token`n"),
        ($production + "DOTNET_Database__Path=/other.db`n"),
        $production.Replace("AdminWeb__KeyRingPath=$keys", "AdminWeb__KeyRingPath=$(Join-Path $dir 'data/keys')"),
        $production.Replace("AdminWeb__KeyRingPath=$keys", 'AdminWeb__KeyRingPath=relative')
    )) {
        [IO.File]::WriteAllText($api, $invalid)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid production configuration was accepted.' }
    }
    $turnstile = "AdminWeb__Turnstile__Enabled=true`nAdminWeb__Turnstile__SiteKey=test-site`nAdminWeb__Turnstile__SecretKey=test-secret-key`nAdminWeb__Turnstile__Hostname=admin.example.com`n"
    [IO.File]::WriteAllText($api, ($production + $turnstile).Replace('AdminWeb__NetworkOnlyApproved=true', 'AdminWeb__NetworkOnlyApproved=false'))
    & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api
    foreach ($invalid in @(
        $turnstile.Replace('Enabled=true', 'Enabled=maybe'),
        $turnstile.Replace('test-site', 'replace-with-site-key'),
        $turnstile.Replace('test-secret-key', ''),
        $turnstile.Replace('admin.example.com', 'https://admin.example.com/login')
    )) {
        [IO.File]::WriteAllText($api, $production + $invalid)
        $failed = $false
        try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
        catch { $failed = $true }
        if (-not $failed) { throw 'Invalid Turnstile configuration was accepted.' }
    }
    [IO.File]::WriteAllText($api, ($production + $turnstile).Replace('AdminWeb__NetworkOnlyApproved=true', 'AdminWeb__NetworkOnlyApproved=maybe'))
    $failed = $false
    try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
    catch { $failed = $true }
    if (-not $failed) { throw 'Invalid network approval was accepted with Turnstile enabled.' }
    $target = Join-Path $dir 'real-storage'
    $link = Join-Path $dir 'linked-storage'
    New-Item -ItemType Directory -Path $target | Out-Null
    # Junctions do not require symlink privileges on Windows.
    $linkType = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    New-Item -ItemType $linkType -Path $link -Target $target | Out-Null
    try {
        [IO.File]::WriteAllText($bot, $production)
        foreach ($invalid in @(
            $production.Replace("AdminWeb__KeyRingPath=$keys", "AdminWeb__KeyRingPath=$(Join-Path $link 'keys')"),
            $production.Replace("Database__Path=$db", "Database__Path=$(Join-Path $link 'test.db')")
        )) {
            if ($invalid.Contains('Database__Path=' + (Join-Path $link 'test.db'))) {
                [IO.File]::WriteAllText($bot, $invalid)
            }
            [IO.File]::WriteAllText($api, $invalid)
            $failed = $false
            try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api | Out-Null }
            catch { $failed = $true }
            if (-not $failed) { throw 'Linked production storage path was accepted.' }
        }
        [IO.File]::WriteAllText($bot, $valid)
        [IO.File]::WriteAllText($api, $valid)
        foreach ($invalidBackup in @(
            $backupValid.Replace("BACKUP_DIR=$destination", "BACKUP_DIR=$(Join-Path $link 'backup')"),
            $backupValid.Replace("BACKUP_PASSPHRASE_FILE=$pass", "BACKUP_PASSPHRASE_FILE=$(Join-Path $link 'pass')"),
            $backupValid.Replace("ADMIN_API_DLL=$dll", "ADMIN_API_DLL=$(Join-Path $link 'Api.dll')")
        )) {
            [IO.File]::WriteAllText($backup, $invalidBackup)
            $failed = $false
            try { & (Join-Path $PSScriptRoot 'check-service-config.ps1') -BotEnv $bot -ApiEnv $api -BackupEnv $backup | Out-Null }
            catch { $failed = $true }
            if (-not $failed) { throw 'Linked backup path was accepted.' }
        }
    }
    finally { Remove-Item -LiteralPath $link -Force }
    Write-Output 'Service configuration preflight tests passed.'
}
finally {
    $resolved = [IO.Path]::GetFullPath($dir)
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -and (Split-Path $resolved -Leaf) -like 'drift-config-test-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
