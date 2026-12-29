using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Application.Administration;
using Application.Bottles.Contracts;
using Application.Common;
using Application.BlindExchange;
using Application.Stories;
using Application.Risk.Contracts;
using Infrastructure.Sqlite;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Telegram.Bot;
using System.Net;
using System.Threading.RateLimiting;
using Api;

if (args.Length > 0 && args[0] == "recover-web-admin")
{
    Environment.ExitCode = await WebAdminRecovery.RunAsync(args);
    return;
}
if (args.Length > 0 && args[0] == "verify-admin-keyring")
{
    Environment.ExitCode = await AdminKeyRingProbe.VerifyAsync(args);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var rolloutSetting = builder.Configuration["Analytics:NotificationRolloutDateUtc"];
DateOnly? notificationRollout = null;
if (!string.IsNullOrWhiteSpace(rolloutSetting))
{
    if (!DateOnly.TryParseExact(rolloutSetting, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
        System.Globalization.DateTimeStyles.None, out var parsedRollout) || parsedRollout > DateOnly.FromDateTime(DateTime.UtcNow))
        throw new InvalidOperationException("Analytics:NotificationRolloutDateUtc must be a past or current UTC date (yyyy-MM-dd).");
    notificationRollout = parsedRollout;
}
if (!builder.Environment.IsDevelopment())
{
    var listener = AdminListenerPolicy.Validate(builder.Configuration["urls"],
        builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any(),
        !string.IsNullOrWhiteSpace(builder.Configuration["http_ports"]) ||
        !string.IsNullOrWhiteSpace(builder.Configuration["https_ports"]));
    builder.WebHost.UseUrls(listener);
}
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
// Hosting request diagnostics can include query strings. Do not log request URLs.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
builder.Services.AddAntiforgery();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("blind-portal", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 12, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
});
var turnstile = builder.Configuration.GetSection("AdminWeb:Turnstile").Get<TurnstileSettings>() ?? new(false, "", "", "");
turnstile.Validate();
if (!builder.Environment.IsDevelopment())
    turnstile.ValidateProductionDecision(builder.Configuration.GetValue<bool>("AdminWeb:NetworkOnlyApproved"));
builder.Services.AddSingleton(turnstile);
builder.Services.AddHttpClient<TurnstileVerifier>(client => client.Timeout = TimeSpan.FromSeconds(5));
var blindOptions = builder.Configuration.GetSection("BlindExchange").Get<BlindExchangeOptions>() ?? new();
var moderatorIds = builder.Configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? [];
if (!builder.Environment.IsDevelopment()) ProductionModerationPolicy.Validate(moderatorIds);
blindOptions.ValidateReviewReadiness(moderatorIds);
blindOptions.ValidateProductionDelivery(builder.Environment.IsDevelopment());
blindOptions.ValidateWebReviewer(moderatorIds);
var allowedAdminIps = ReadIps(builder.Configuration.GetSection("AdminWeb:AllowedRemoteIps").Get<string[]>());
if (!builder.Environment.IsDevelopment())
{
    if (allowedAdminIps.Count == 0) throw new InvalidOperationException("Production requires AdminWeb:AllowedRemoteIps; expose the admin panel only through a VPN or fixed trusted egress IP.");
}
var trustedProxyIps = ReadIps(builder.Configuration.GetSection("AdminWeb:TrustedProxyIps").Get<string[]>());
if (!builder.Environment.IsDevelopment()) AdminListenerPolicy.ValidateAccessIps(allowedAdminIps, trustedProxyIps);
var keyRingPath = builder.Configuration["AdminWeb:KeyRingPath"] ?? "data/keys";
if (!builder.Environment.IsDevelopment() && !Path.IsPathFullyQualified(keyRingPath))
    throw new InvalidOperationException("Production requires an absolute AdminWeb:KeyRingPath on persistent storage.");
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = trustedProxyIps.Count > 0
        ? ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        : ForwardedHeaders.None;
    options.ForwardLimit = 1;
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
    foreach (var ip in trustedProxyIps) options.KnownProxies.Add(ip);
});
var keyRingDirectory = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, keyRingPath));
builder.Services.AddDataProtection().SetApplicationName("DriftBottle.Admin").PersistKeysToFileSystem(new DirectoryInfo(keyRingDirectory));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.LoginPath = "/admin/login";
    options.Cookie.Name = "DriftBottle.Admin";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.SlidingExpiration = false;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnValidatePrincipal = async context =>
    {
        var store = context.HttpContext.RequestServices.GetRequiredService<SqliteStore>();
        if (context.Principal is null || !await WebAdminSession.IsCurrentAsync(store, context.Principal, context.HttpContext.RequestAborted))
            context.RejectPrincipal();
    };
});
builder.Services.AddAuthorization();
builder.Services.AddHttpsRedirection(options =>
{
    options.HttpsPort = builder.Configuration.GetValue("AdminWeb:HttpsPort", 443);
    options.RedirectStatusCode = StatusCodes.Status308PermanentRedirect;
});
builder.Services.AddHsts(options =>
{
    options.MaxAge = TimeSpan.FromDays(180);
    options.IncludeSubDomains = false;
    options.Preload = false;
});

var configuredPath = builder.Configuration["Database:Path"];
if (!builder.Environment.IsDevelopment() && (string.IsNullOrWhiteSpace(configuredPath) || !Path.IsPathFullyQualified(configuredPath)))
    throw new InvalidOperationException("Production requires an absolute Database:Path shared with the Bot service.");
if (!builder.Environment.IsDevelopment())
    StorageIsolationPolicy.Validate(configuredPath!, keyRingPath);
Directory.CreateDirectory(keyRingDirectory);
var databasePath = string.IsNullOrWhiteSpace(configuredPath)
    ? Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "Bot", "data", "drift-bottle.db"))
    : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configuredPath));
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
var store = SqliteStore.FromDatabasePath(databasePath, new Application.Common.SystemClock());
await store.InitializeAsync();
if (!blindOptions.Enabled) await store.CloseDisabledExchangesAsync(DateTimeOffset.UtcNow, CancellationToken.None);
await AdminKeyRingProbe.EnsureAsync(store, keyRingDirectory);
var dummyAdminHash = WebAdminPasswords.Hash(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
if ((await store.ListWebAdminsAsync(CancellationToken.None)).Count == 0)
{
    var bootstrapName = builder.Configuration["AdminWeb:Username"] ?? "";
    var bootstrapHash = builder.Configuration["AdminWeb:PasswordHash"] ?? "";
    if (builder.Environment.IsDevelopment() && bootstrapHash.Length == 0 &&
        builder.Configuration["AdminWeb:Password"] is { } devPassword)
        bootstrapHash = WebAdminPasswords.Hash(devPassword);
    await store.BootstrapWebAdminAsync(bootstrapName, bootstrapHash, CancellationToken.None);
}
await BlindWebReviewerReadiness.ValidateAsync(store, blindOptions, CancellationToken.None);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<IAdminRepository>(store);
builder.Services.AddSingleton<IProductAnalyticsRepository>(store);
builder.Services.AddSingleton<IPhotoBottleRepository>(store);
builder.Services.AddSingleton<IBlindExchangeRepository>(store);
builder.Services.AddSingleton<IStoryRepository>(store);
builder.Services.AddSingleton<IBanRepository>(store);
builder.Services.AddSingleton<IUserRateLimitRepository>(store);
builder.Services.AddSingleton<IDatabaseHealthRepository>(store);
builder.Services.AddSingleton<IClock, Application.Common.SystemClock>();
builder.Services.AddSingleton(sp => new BlindExchangeService(
    sp.GetRequiredService<IBlindExchangeRepository>(), sp.GetRequiredService<IClock>(), blindOptions,
    builder.Configuration.GetSection("Moderation:AdminUserIds").Get<long[]>() ?? []));
builder.Services.AddSingleton<AdminService>();

var app = builder.Build();
app.UseForwardedHeaders();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/admin"))
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        context.Response.Headers["Content-Security-Policy"] = turnstile.Enabled
            ? "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; script-src https://challenges.cloudflare.com; frame-src https://challenges.cloudflare.com; connect-src 'self' https://challenges.cloudflare.com; base-uri 'none'; form-action 'self'; frame-ancestors 'none'"
            : "default-src 'none'; style-src 'unsafe-inline'; img-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    }
    if (context.Request.Path.StartsWithSegments("/admin") && allowedAdminIps.Count > 0)
    {
        var remoteIp = NormalizeIp(context.Connection.RemoteIpAddress);
        if (remoteIp is null || !allowedAdminIps.Contains(remoteIp))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    await next();
});
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
    app.UseWhen(context =>
        !(context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote) &&
          (context.Request.Path == "/health/live" || context.Request.Path == "/health/ready")),
        branch => branch.UseHttpsRedirection());
}
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
BlindParticipantPortal.Map(app, blindOptions, moderatorIds, builder.Configuration["Telegram:BotToken"]);
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" })).AllowAnonymous();
app.MapGet("/health/ready", async (IDatabaseHealthRepository health, IConfiguration config, CancellationToken ct) =>
{
    try
    {
        if (!await health.IsDatabaseReadyAsync(ct)) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (!await BlindWebReviewerReadiness.IsReadyAsync(store, blindOptions, ct))
            return Results.Json(new { status = "degraded", reason = "blind_web_reviewer_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var moderatorExchanges = await health.GetModeratorBlindExchangesAsync(moderatorIds, ct);
        if (moderatorExchanges > 0)
            return Results.Json(new { status = "degraded", reason = "blind_moderator_participation", moderatorExchanges }, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (await health.GetOverdueBlindUploadAttemptsAsync(DateTimeOffset.UtcNow.AddMinutes(-5), ct) > 0)
            return Results.Json(new { status = "degraded", reason = "blind_upload_requires_review" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var uncertainBlind = await health.GetUncertainBlindExchangesAsync(ct);
        if (uncertainBlind > 0)
            return Results.Json(new { status = "degraded", reason = "blind_delivery_requires_review", uncertainBlindExchanges = uncertainBlind }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var failedPortalNotices = await health.GetFailedBlindPortalNoticesAsync(DateTimeOffset.UtcNow, ct);
        if (failedPortalNotices > 0)
            return Results.Json(new { status = "degraded", reason = "blind_portal_notice_failed", failedPortalNotices }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var expiredReviewCopies = await health.GetExpiredBlindReviewCopiesAsync(DateTimeOffset.UtcNow, ct);
        if (expiredReviewCopies > 0)
            return Results.Json(new { status = "degraded", reason = "blind_review_copy_cleanup_overdue", expiredBlindReviewCopies = expiredReviewCopies }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var stalledCopies = await health.GetStalledBlindReviewCopiesAsync(DateTimeOffset.UtcNow, ct);
        if (stalledCopies > 0)
            return Results.Json(new { status = "degraded", reason = "blind_review_copy_cleanup_stalled", stalledBlindReviewCopies = stalledCopies }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var pendingOutbox = await health.GetPendingOutboxDeliveriesAsync(ct);
        var graceMinutes = Math.Clamp(config.GetValue("Ops:OutboxGraceMinutes", 5), 0, 60);
        var overdueOutbox = await health.GetDueOutboxDeliveriesAsync(DateTimeOffset.UtcNow.AddMinutes(-graceMinutes), ct);
        var severeAlerts = await health.GetOverdueSevereReportAlertsAsync(DateTimeOffset.UtcNow.AddMinutes(-graceMinutes), ct);
        if (severeAlerts > 0)
            return Results.Json(new { status = "degraded", reason = "severe_report_alert_overdue", overdueSevereReportAlerts = severeAlerts }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var failedNotifications = await health.GetFailedNotificationDeliveriesAsync(ct);
        if (failedNotifications > 0)
            return Results.Json(new { status = "degraded", reason = "notification_delivery_failed", failedNotifications }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var maxPendingOutbox = config.GetValue("Ops:MaxPendingOutboxDeliveries", 100);
        if (maxPendingOutbox > 0 && overdueOutbox >= maxPendingOutbox)
            return Results.Json(new { status = "degraded", reason = "notification_outbox_backlog", pendingOutboxDeliveries = pendingOutbox, overdueOutboxDeliveries = overdueOutbox }, statusCode: StatusCodes.Status503ServiceUnavailable);
        return Results.Ok(new { status = "ready", pendingOutboxDeliveries = pendingOutbox, overdueOutboxDeliveries = overdueOutbox });
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        throw;
    }
    catch
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.MapGet("/admin/login", (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
    Results.Content(LoginPage(antiforgery.GetAndStoreTokens(context).RequestToken ?? "", null, turnstile), "text/html; charset=utf-8"));

app.MapPost("/admin/login", async (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, SqliteStore store, AdminService service) =>
{
    const long maxLoginBodyBytes = 16 * 1024;
    if (context.Request.ContentLength > maxLoginBodyBytes)
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    var bodyLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = maxLoginBodyBytes;
    var limits = context.RequestServices.GetRequiredService<IUserRateLimitRepository>();
    var now = DateTimeOffset.UtcNow;
    var ip = context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown";
    var ipKey = RateLimitKey.From(ip);
    if (!await limits.TryAcquireAsync(ipKey, "admin-login-ip", now, 10, TimeSpan.FromMinutes(15), context.RequestAborted))
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    var inputUser = form["username"].ToString();
    var inputPassword = form["password"].ToString();
    var account = WebAdminPasswords.ValidUsername(inputUser) ? await store.FindWebAdminAsync(inputUser, context.RequestAborted) : null;
    var accountLimitKey = RateLimitKey.AdminLoginAccount(account?.Username);
    if (!await limits.TryAcquireAsync(accountLimitKey, "admin-login-user", now, 10, TimeSpan.FromMinutes(15), context.RequestAborted))
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    if (!await context.RequestServices.GetRequiredService<TurnstileVerifier>().VerifyAsync(form["cf-turnstile-response"].ToString(), context.RequestAborted))
    {
        await service.RecordAsync(0, "auth.challenge_failed", ipKey.ToString(System.Globalization.CultureInfo.InvariantCulture), "人机验证失败或服务不可用", context.RequestAborted);
        return Results.Content(LoginPage(antiforgery.GetAndStoreTokens(context).RequestToken ?? "", "人机验证失败，请重新验证。", turnstile), "text/html; charset=utf-8", statusCode: 401);
    }
    var passwordValid = WebAdminPasswords.Verify(inputPassword, account?.PasswordHash ?? dummyAdminHash);
    if (account is null || !account.Enabled || !passwordValid)
    {
        await service.RecordAsync(0, "auth.login_failed", ipKey.ToString(System.Globalization.CultureInfo.InvariantCulture), "账号或密码错误", context.RequestAborted);
        var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
        return Results.Content(LoginPage(token, "账号或密码错误；请检查服务端 AdminWeb 配置。", turnstile), "text/html; charset=utf-8", statusCode: 401);
    }

    var username = account.Username;
    var auditId = AdminAuditIdentity.FromUsername(username);
    await service.RecordAsync(auditId, "auth.login_success", ipKey.ToString(System.Globalization.CultureInfo.InvariantCulture), "管理员登录成功", context.RequestAborted);
    var claims = new[]
    {
        new Claim(ClaimTypes.Name, username),
        new Claim(ClaimTypes.NameIdentifier, auditId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new Claim("credential_version", account.SecurityStamp),
        new Claim(ClaimTypes.Role, "Administrator")
    };
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Redirect("/admin");
}).AllowAnonymous().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024));

var admin = app.MapGroup("/admin").RequireAuthorization();
admin.MapGet("/blind-photo/{exchangeId:guid}/{userId:long}", async (Guid exchangeId, long userId, HttpContext context, IBlindExchangeRepository blind, AdminService service, CancellationToken ct) =>
{
    if (!blindOptions.CanUseWebReview(context.User.Identity?.Name)) return Results.NotFound();
    if (!await AllowAdminPhotoPreviewAsync(context, ct)) return Results.StatusCode(429);
    context.Response.Headers.CacheControl = "private, no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    var token = context.RequestServices.GetRequiredService<IConfiguration>()["Telegram:BotToken"];
    if (string.IsNullOrWhiteSpace(token)) return Results.Problem("Telegram Bot token is not configured for photo preview.", statusCode: 503);
    try
    {
        var bytes = await BlindPhotoPreview.ReadAsync(blind, exchangeId, userId, blindOptions.WebReviewerTelegramUserId,
            (fileId, tokenCt) => TelegramPhotoDownloader.DownloadAsync(token, fileId, tokenCt),
            auditCt => service.RecordAsync(AdminAuditId(context), "blind.photo.preview", exchangeId.ToString("D"),
                "查看盲盒审核照片，提交者 " + userId.ToString(System.Globalization.CultureInfo.InvariantCulture), auditCt), ct);
        if (bytes is null) return Results.NotFound();
        var reviewedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var challenge = await blind.IssueReviewApprovalAsync(AdminAuditId(context), exchangeId, userId, DateTimeOffset.UtcNow, ct, reviewedHash);
        if (challenge is null || !await WebAdminSession.IsCurrentAsync(context.RequestServices.GetRequiredService<SqliteStore>(), context.User, ct))
            return Results.NotFound();
        return Results.File(bytes, "image/jpeg");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
    catch (PhotoDownloadBusyException) { return Results.StatusCode(503); }
    catch (TimeoutException) { return Results.StatusCode(504); }
    catch (ImageTooLargeException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
    catch (Exception ex)
    {
        app.Logger.LogWarning("Telegram blind photo preview failed for exchange {ExchangeId} ({ErrorType})", exchangeId, ex.GetType().Name);
        return Results.Problem("Unable to load the blind review image from Telegram.", statusCode: 502);
    }
});
admin.MapGet("/photo/{bottleId:guid}", async (Guid bottleId, HttpContext context, IPhotoBottleRepository photos, AdminService service, CancellationToken ct) =>
{
    if (!await AllowAdminPhotoPreviewAsync(context, ct)) return Results.StatusCode(429);
    context.Response.Headers.CacheControl = "private, no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    var token = context.RequestServices.GetRequiredService<IConfiguration>()["Telegram:BotToken"];
    if (string.IsNullOrWhiteSpace(token)) return Results.Problem("Telegram Bot token is not configured for photo preview.", statusCode: 503);
    try
    {
        var bytes = await PendingPhotoPreview.ReadAsync(photos, bottleId,
            (fileId, tokenCt) => TelegramPhotoDownloader.DownloadAsync(token, fileId, tokenCt),
            auditCt => service.RecordAsync(AdminAuditId(context), "photo.preview", bottleId.ToString("D"), "查看待审照片", auditCt), ct);
        if (bytes is null || !await WebAdminSession.IsCurrentAsync(context.RequestServices.GetRequiredService<SqliteStore>(), context.User, ct))
            return Results.NotFound();
        return Results.File(bytes, PhotoMediaType.Detect(bytes)!);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        throw;
    }
    catch (PhotoDownloadBusyException) { return Results.StatusCode(503); }
    catch (TimeoutException) { return Results.StatusCode(504); }
    catch (ImageTooLargeException)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning("Telegram photo preview failed for pending bottle {BottleId} ({ErrorType})", bottleId, ex.GetType().Name);
        return Results.Problem("Unable to load the pending image from Telegram.", statusCode: 502);
    }
});
admin.MapGet("", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, string? q, long? user, int? storyPage, int? blindPage, int? riskPage, int? reportPage, int? messagePage, int? photoPage, int? feedbackPage, int? uploadPage, int? alertPage, int? noticePage, int? storyNoticePage, int? feedbackNoticePage, int? conversationNoticePage, int? activityNoticePage, CancellationToken ct) =>
{
    var pages = new Dictionary<string, int>
    {
        ["storyPage"] = Application.Common.Paging.NormalizePage(storyPage ?? 1),
        ["blindPage"] = Application.Common.Paging.NormalizePage(blindPage ?? 1),
        ["uploadPage"] = Application.Common.Paging.NormalizePage(uploadPage ?? 1),
        ["riskPage"] = Application.Common.Paging.NormalizePage(riskPage ?? 1),
        ["alertPage"] = Application.Common.Paging.NormalizePage(alertPage ?? 1),
        ["noticePage"] = Application.Common.Paging.NormalizePage(noticePage ?? 1),
        ["storyNoticePage"] = Application.Common.Paging.NormalizePage(storyNoticePage ?? 1),
        ["conversationNoticePage"] = Application.Common.Paging.NormalizePage(conversationNoticePage ?? 1),
        ["activityNoticePage"] = Application.Common.Paging.NormalizePage(activityNoticePage ?? 1),
        ["feedbackNoticePage"] = Application.Common.Paging.NormalizePage(feedbackNoticePage ?? 1),
        ["reportPage"] = Application.Common.Paging.NormalizePage(reportPage ?? 1),
        ["messagePage"] = Application.Common.Paging.NormalizePage(messagePage ?? 1),
        ["photoPage"] = Application.Common.Paging.NormalizePage(photoPage ?? 1),
        ["feedbackPage"] = Application.Common.Paging.NormalizePage(feedbackPage ?? 1)
    };
    string QueueLink(string key, int page, string label)
    {
        var query = pages.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        query[key] = page.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(q)) query["q"] = q;
        if (user is not null) query["user"] = user.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var url = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString("/admin", query);
        return $" <a href='{H(url)}'>{H(label)}</a>";
    }
    void QueuePages(StringBuilder output, string key, int count, int size, string label)
    {
        var page = pages[key];
        if (page > 1) output.Append(QueueLink(key, page - 1, label + "上一页"));
        if (count == size && page < Application.Common.Paging.MaxPage)
            output.Append(QueueLink(key, page + 1, label + "下一页"));
    }
    var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    var stats = await service.GetDashboardAsync(ct);
    var product = await service.GetProductAnalyticsAsync(ct);
    var comparison = notificationRollout is { } rollout
        ? await store.GetAuthorReturnComparisonAsync(rollout, DateTimeOffset.UtcNow, ct) : null;
    var html = new StringBuilder(PageStart("管理员后台"));
    html.AppendLine("<header><strong>漂流瓶管理台</strong><span>管理员：").Append(H(context.User.Identity?.Name)).AppendLine("</span><form method='post' action='/admin/logout'>").Append(Token(token)).AppendLine("<button>退出</button></form></header>");
    html.AppendLine("<main><section><h2>管理员账号</h2><p>账号变更会使该账号已有会话失效。至少保留一个启用账号。</p>");
    foreach (var account in await store.ListWebAdminsAsync(ct))
    {
        html.Append("<article><strong>").Append(H(account.Username)).Append(account.Enabled ? " · 启用" : " · 停用")
            .Append("</strong><form method='post' action='/admin/accounts/change'>").Append(Token(token))
            .Append("<input type='hidden' name='username' value='").Append(H(account.Username))
            .Append("'><input type='hidden' name='action' value='").Append(account.Enabled ? "disable" : "enable")
            .Append("'>").Append(AdminReauthInput()).Append("<button>").Append(account.Enabled ? "停用" : "启用").Append("</button></form>")
            .Append("<form method='post' action='/admin/accounts/change'>").Append(Token(token))
            .Append("<input type='hidden' name='username' value='").Append(H(account.Username))
            .Append("'><input type='hidden' name='action' value='reset'><label>新密码<input type='password' name='password' minlength='16' maxlength='256' autocomplete='new-password' required></label>").Append(AdminReauthInput()).Append("<button>重置密码</button></form></article>");
    }
    html.Append("<p>每次账号操作都需要输入当前管理员密码。</p><form method='post' action='/admin/accounts/change'>").Append(Token(token))
        .Append("<input type='hidden' name='action' value='create'><label>新账号<input name='username' minlength='3' maxlength='48' required></label><label>密码<input type='password' name='password' minlength='16' maxlength='256' autocomplete='new-password' required></label>").Append(AdminReauthInput()).Append("<button>创建管理员</button></form></section>");
    var oldestAlertWait = stats.OldestSevereReportAlertUtc is { } oldestAlert
        ? $"{Math.Max(0, (DateTimeOffset.UtcNow - oldestAlert).TotalMinutes):0} 分钟"
        : "无待发送";
    var failedAlerts = await store.ListFailedRiskAlertsAsync(51, Application.Common.Paging.Offset(pages["alertPage"], 50), ct);
    if (failedAlerts.Count > 0)
    {
        html.Append("<section><h2>严重举报通知失败</h2><p>先确认举报仍需处理，且接收者已恢复 Bot 私聊权限。</p>");
        foreach (var alert in failedAlerts.Take(50))
        {
            html.Append("<article>任务 ").Append(H(alert.Kind)).Append(":").Append(alert.Id)
                .Append(" · 接收者 ").Append(alert.AdminUserId);
            if (moderatorIds.Contains(alert.AdminUserId))
                html.Append("<form method='post' action='/admin/risk-alert/requeue'>").Append(Token(token))
                    .Append("<input type='hidden' name='kind' value='").Append(H(alert.Kind))
                    .Append("'><input type='hidden' name='id' value='").Append(alert.Id)
                    .Append("'>").Append(AdminReauthInput()).Append("<button>重新发送</button></form>");
            else html.Append(" · 接收者已不在配置中，请直接处理举报");
            html.Append("</article>");
        }
        if (pages["alertPage"] > 1) html.Append(QueueLink("alertPage", pages["alertPage"] - 1, "失败告警上一页"));
        if (failedAlerts.Count > 50 && pages["alertPage"] < Application.Common.Paging.MaxPage)
            html.Append(QueueLink("alertPage", pages["alertPage"] + 1, "失败告警下一页"));
        html.Append("</section>");
    }
    else if (pages["alertPage"] > 1) html.Append(QueueLink("alertPage", pages["alertPage"] - 1, "失败告警上一页"));
    var failedNotices = await store.ListFailedBlindNoticesAsync(51, Application.Common.Paging.Offset(pages["noticePage"], 50), ct);
    if (failedNotices.Count > 0)
    {
        html.Append("<section><h2>盲盒通知失败</h2><p>确认用户已恢复私聊权限后，可重新排队通知；不会发送照片。</p>");
        foreach (var notice in failedNotices.Take(50))
            html.Append("<article>").Append(H(notice.Kind)).Append(" · 交换 ").Append(notice.ExchangeId)
                .Append(" · 接收者 ").Append(notice.RecipientUserId)
                .Append("<form method='post' action='/admin/blind/notice-requeue'>").Append(Token(token))
                .Append("<input type='hidden' name='kind' value='").Append(H(notice.Kind))
                .Append("'><input type='hidden' name='id' value='").Append(notice.Id)
                .Append("'>").Append(AdminReauthInput()).Append("<button name='action' value='requeue'>重新排队</button>")
                .Append(notice.Kind == "portal" ? "" : "<button name='action' value='dismiss'>取消投递</button>").Append("</form></article>");
        if (pages["noticePage"] > 1) html.Append(QueueLink("noticePage", pages["noticePage"] - 1, "失败通知上一页"));
        if (failedNotices.Count > 50 && pages["noticePage"] < Application.Common.Paging.MaxPage)
            html.Append(QueueLink("noticePage", pages["noticePage"] + 1, "失败通知下一页"));
        html.Append("</section>");
    }
    else if (pages["noticePage"] > 1) html.Append(QueueLink("noticePage", pages["noticePage"] - 1, "失败通知上一页"));
    var activityNotices = await store.ListFailedActivityNoticesAsync(51, Application.Common.Paging.Offset(pages["activityNoticePage"], 50), ct);
    if (activityNotices.Count > 0)
    {
        html.Append("<section><h2>活动通知投递失败</h2><p>重新排队后会再次检查通知资格及当前状态。</p>");
        foreach (var notice in activityNotices.Take(50))
            html.Append("<article>").Append(H(notice.NotificationType)).Append(" · ").Append(H(notice.BucketStartUtc.ToString("u")))
                .Append("<form method='post' action='/admin/activity-notice/recover'>").Append(Token(token))
                .Append("<input type='hidden' name='id' value='").Append(notice.Id)
                .Append("'>").Append(AdminReauthInput()).Append("<button name='action' value='requeue'>重新排队</button><button name='action' value='dismiss'>取消投递</button></form></article>");
        QueuePages(html, "activityNoticePage", activityNotices.Count, 51, "活动通知");
        html.Append("</section>");
    }
    else QueuePages(html, "activityNoticePage", 0, 51, "活动通知");
    var conversationNotices = await store.ListFailedConversationDeliveriesAsync(51, Application.Common.Paging.Offset(pages["conversationNoticePage"], 50), ct);
    if (conversationNotices.Count > 0)
    {
        html.Append("<section><h2>匿名回复投递失败</h2><p>确认私聊权限恢复后重新排队。</p>");
        foreach (var notice in conversationNotices.Take(50))
            html.Append("<article>消息 ").Append(notice.MessageId)
                .Append("<form method='post' action='/admin/conversation-notice/requeue'>").Append(Token(token))
                .Append("<input type='hidden' name='id' value='").Append(notice.Id)
                .Append("'>").Append(AdminReauthInput()).Append("<button name='action' value='requeue'>重新排队</button><button name='action' value='dismiss'>取消投递</button></form></article>");
        QueuePages(html, "conversationNoticePage", conversationNotices.Count, 51, "匿名回复通知");
        html.Append("</section>");
    }
    else QueuePages(html, "conversationNoticePage", 0, 51, "匿名回复通知");
    var storyNotices = await store.ListFailedStoryNoticesAsync(51, Application.Common.Paging.Offset(pages["storyNoticePage"], 50), ct);
    if (storyNotices.Count > 0)
    {
        html.Append("<section><h2>接龙完结通知失败</h2><p>确认接收者已恢复私聊权限后，可重新排队通知。</p>");
        foreach (var notice in storyNotices.Take(50))
            html.Append("<article>接龙 ").Append(notice.StoryId).Append(" · 接收者 ").Append(notice.RecipientUserId)
                .Append("<form method='post' action='/admin/story-notice/requeue'>").Append(Token(token))
                .Append("<input type='hidden' name='id' value='").Append(notice.Id)
                .Append("'>").Append(AdminReauthInput()).Append("<button name='action' value='requeue'>重新排队</button><button name='action' value='dismiss'>取消投递</button></form></article>");
        if (pages["storyNoticePage"] > 1) html.Append(QueueLink("storyNoticePage", pages["storyNoticePage"] - 1, "接龙通知上一页"));
        if (storyNotices.Count > 50 && pages["storyNoticePage"] < Application.Common.Paging.MaxPage)
            html.Append(QueueLink("storyNoticePage", pages["storyNoticePage"] + 1, "接龙通知下一页"));
        html.Append("</section>");
    }
    else if (pages["storyNoticePage"] > 1) html.Append(QueueLink("storyNoticePage", pages["storyNoticePage"] - 1, "接龙通知上一页"));
    var feedbackNotices = await store.ListFailedFeedbackNoticesAsync(51, Application.Common.Paging.Offset(pages["feedbackNoticePage"], 50), ct);
    if (feedbackNotices.Count > 0)
    {
        html.Append("<section><h2>反馈通知失败</h2><p>确认管理员已恢复私聊权限后，可重新排队未处理反馈的通知。</p>");
        foreach (var notice in feedbackNotices.Take(50))
            html.Append("<article>反馈 #").Append(notice.FeedbackId).Append(" · 管理员 ").Append(notice.AdminUserId)
                .Append("<form method='post' action='/admin/feedback-notice/requeue'>").Append(Token(token))
                .Append("<input type='hidden' name='id' value='").Append(notice.Id)
                .Append("'>").Append(AdminReauthInput()).Append("<button name='action' value='requeue'>重新排队</button><button name='action' value='dismiss'>取消投递</button></form></article>");
        if (pages["feedbackNoticePage"] > 1) html.Append(QueueLink("feedbackNoticePage", pages["feedbackNoticePage"] - 1, "反馈通知上一页"));
        if (feedbackNotices.Count > 50 && pages["feedbackNoticePage"] < Application.Common.Paging.MaxPage)
            html.Append(QueueLink("feedbackNoticePage", pages["feedbackNoticePage"] + 1, "反馈通知下一页"));
        html.Append("</section>");
    }
    else if (pages["feedbackNoticePage"] > 1) html.Append(QueueLink("feedbackNoticePage", pages["feedbackNoticePage"] - 1, "反馈通知上一页"));
    html.AppendLine("<section class='metrics'>").Append(Metric("活跃瓶子", stats.ActiveBottles)).Append(Metric("举报记录", stats.PendingReports)).Append(Metric("通知队列待投递", stats.PendingOutboxDeliveries)).Append(Metric("匿名回复永久投递失败", stats.FailedConversationDeliveries)).Append(Metric("接龙完结通知永久失败", stats.FailedStoryDeliveries)).Append(Metric("反馈通知永久失败", stats.FailedFeedbackNotifications)).Append(Metric("盲盒通知永久失败", stats.FailedBlindNotifications)).Append(Metric("严重举报通知待发送", stats.PendingSevereReportAlerts)).Append(MetricText("最老告警等待", oldestAlertWait)).Append(Metric("当前封禁", stats.ActiveBans)).Append(Metric("用户状态", stats.UsersWithState)).AppendLine("</section>");
    html.AppendLine("<section><h2>内测数据（UTC）</h2><div class='metrics'>")
        .Append(Metric("日活（今日）", product.DailyActiveUsers))
        .Append(Metric("累计注册", product.RegisteredUsers))
        .Append(MetricText("次日留存", MetricPresentation.Ratio(product.DayOneRetainedUsers, product.DayOneCohortUsers, "无成熟样本")))
        .Append(MetricText("7 日留存", MetricPresentation.Ratio(product.DaySevenRetainedUsers, product.DaySevenCohortUsers, "无成熟样本")))
        .Append(MetricText("近 7 日人均捞取", product.AveragePickupsPerActiveUser.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))
        .Append(MetricText("近 7 日人均发布", product.AveragePublishesPerActiveUser.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))
        .Append(MetricText("捞后回复率", MetricPresentation.Ratio(product.MatureReplyConverters, product.MatureReplyPickups, "无成熟样本")))
        .Append(MetricText("近 7 日发布瓶子举报率", MetricPresentation.Ratio(product.ReportedBottlesInReportWindow, product.PublishedBottlesInReportWindow)))
        .Append(MetricText("通知后查看轨迹", MetricPresentation.Ratio(product.EngagementTimelineOpeners, product.EngagementNotificationRecipients)))
        .Append(MetricText("发瓶作者次日回访", MetricPresentation.Ratio(product.FirstPublishNextDayAuthors, product.FirstPublishMatureAuthors, "无成熟样本")))
        .Append(MetricText("7 日夜海活动占比", MetricPresentation.Ratio(product.SevenDayNightSeaEvents, product.SevenDayBottleActivityEvents)))
        .Append(MetricText("7 日深夜时段互动占比", MetricPresentation.Ratio(product.SevenDayNightWindowActions, product.SevenDayInteractionActions)))
        .Append(MetricText("7 日夜池捞空率", MetricPresentation.Ratio(product.SevenDayNightSeaEmptyPickups, product.SevenDayNightSeaPickupAttempts)))
        .Append(MetricText("接龙续写率（成熟 7 日队列）", MetricPresentation.Ratio(product.MatureStoryContinuers, product.MatureStoryPickups, "无成熟样本")))
        .AppendLine("</div><p class='muted'>留存按注册 UTC 日统计；D1/D7 仅计入已成熟 cohort，展示最近 30 日 cohort。人均按近 7 日活跃用户计算；捞后回复率按近 30 日且已满 7 天的捞取计算。通知打开率按近 30 日收到互动通知的去重作者计算。夜海活动占比=近 7 日夜海池成功发布/捞取事件÷所有池成功发布/捞取事件；夜池捞空率=夜池无可捞瓶尝试÷（夜池成功捞取+无瓶尝试）。深夜时段互动占比按北京时间 23:00 至次日 03:00 的发布、捞取、捞空、回复、点赞、举报、拉黑和续写事件占近 7 日同类事件计算，不限瓶池。接龙续写率按已满 7 天的捞取用户与瓶子组合计算。历史用户不会回填注册时间。</p></section>");
    html.AppendLine("<p class='muted'>通知后查看轨迹按近 30 日收到捞取点赞汇总或匿名回复的去重作者计算，仅统计对应通知送达后本人点击。接龙续写率按已完整观察 7 天的最近 7 个 UTC 日捞取队列计算，按用户去重，统计捞取对应故事后 7 天内至少续写一次的比例。发瓶作者次日回访按近 30 日已完成观察的首次发瓶作者及 UTC 次日活动计算，不代表通知的因果效果。深夜时段互动包含普通及夜海捞空；历史未埋点的行为不回填。</p>");
    static string CohortText(AuthorReturnCohort cohort) => cohort.Percent is { } percent
        ? $"{cohort.Returned}/{cohort.Authors} · {percent:0.0}%" : "无成熟样本";
    html.Append("<section><h3>通知上线前后作者回访</h3>");
    html.Append("<h4>内测目标对照</h4><div class='metrics'>")
        .Append(MetricText("作者次日回访变化", MetricPresentation.ReturnTarget(comparison)))
        .Append(MetricText("通知后查看轨迹", MetricPresentation.TargetObservation(product.EngagementTimelineOpeners, product.EngagementNotificationRecipients, 30)))
        .Append(MetricText("深夜时段互动占比", MetricPresentation.TargetObservation(product.SevenDayNightWindowActions, product.SevenDayInteractionActions, 25)))
        .Append(MetricText("夜池捞空率", MetricPresentation.TargetObservation(product.SevenDayNightSeaEmptyPickups, product.SevenDayNightSeaPickupAttempts, 10, true)))
        .Append(MetricText("接龙续写率", MetricPresentation.TargetObservation(product.MatureStoryContinuers, product.MatureStoryPickups, 35)))
        .AppendLine("</div><p class='muted'>仅比较已记录的观察值；小样本波动及非随机分组可能影响判断，不能据此证明因果或宣布内测成功。</p>");
    if (comparison is null)
        html.Append("<p>尚未配置真实上线日期，无法比较基线。</p>");
    else
    {
        html.Append("<p>上线 UTC 日期：").Append(comparison.RolloutDateUtc.ToString("yyyy-MM-dd"))
            .Append("；上线前：").Append(CohortText(comparison.Before))
            .Append("；上线后：").Append(CohortText(comparison.After)).Append("；变化：")
            .Append(comparison.ChangePercentagePoints is { } change ? $"{change:+0.0;-0.0;0.0} 个百分点" : "样本不足，无法判断")
            .Append("。前后比较不证明通知导致变化。</p>");
    }
    html.Append("</section><section><h2>瓶子检索</h2><form method='get'><input name='q' placeholder='瓶号、作者 ID 或内容关键词' value='").Append(H(q)).AppendLine("'><button>搜索</button></form>");
    if (!string.IsNullOrWhiteSpace(q))
    {
        var bottles = await service.SearchBottlesAsync(q, 1, 20, ct);
        html.AppendLine("<div class='table-wrap'><table><thead><tr><th>瓶号</th><th>作者</th><th>发布时间</th><th>内容</th><th>状态/操作</th></tr></thead><tbody>");
        foreach (var bottle in bottles)
        {
            html.Append("<tr><td>").Append(H(bottle.BottleNo)).Append("</td><td><a href='/admin?user=").Append(bottle.AuthorUserId).Append("'>").Append(bottle.AuthorUserId).Append("</a></td><td>").Append(H(bottle.CreatedAt.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</td><td class='content'>").Append(H(bottle.Content)).Append("</td><td>").Append(bottle.IsDeleted ? "已删除" : "正常");
            if (!bottle.IsDeleted) html.Append("<form method='post' action='/admin/bottle/delete'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(bottle.Id).Append("'><button class='danger'>删除</button></form>");
            html.AppendLine("</td></tr>");
        }
        html.AppendLine("</tbody></table></div>");
    }
    html.AppendLine("</section><section><h2>举报队列</h2>");
    var reports = await service.ListReportsAsync(pages["reportPage"], 20, ct);
    if (reports.Count == 0) html.AppendLine("<p class='muted'>当前没有未删除瓶子的举报。</p>");
    foreach (var report in reports)
    {
        html.Append("<article><div class='row'><strong>").Append(H(report.BottleNo)).Append("</strong><span>作者 <a href='/admin?user=").Append(report.AuthorUserId).Append("'>").Append(report.AuthorUserId).Append("</a> · 举报人 ").Append(report.ReporterUserId).Append(" · ").Append(H(report.ReportedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</span></div><p>举报理由：").Append(H(report.Reasons)).Append("</p><p>").Append(H(report.Content)).Append("</p><div class='actions'><form method='post' action='/admin/bottle/delete'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(report.BottleId).AppendLine("'><button class='danger'>删除瓶子</button></form><form method='post' action='/admin/user/ban'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='userId' value='").Append(report.AuthorUserId).AppendLine("'><input type='hidden' name='days' value='14'><input type='hidden' name='reason' value='举报审核'><button>封禁作者 14 天</button></form><form method='post' action='/admin/report/review'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='bottleId' value='").Append(report.BottleId).Append("'><input type='hidden' name='authorId' value='").Append(report.AuthorUserId).Append("'><input type='hidden' name='revision' value='").Append(report.Revision).AppendLine("'><button>审核通过，保留</button></form></div></article>");
    }
    QueuePages(html, "reportPage", reports.Count, 20, "瓶子举报");
    html.AppendLine("</section><section><h2>匿名消息举报</h2>");
    var messageReports = await service.ListConversationReportsAsync(pages["messagePage"], 50, ct);
    if (messageReports.Count == 0) html.AppendLine("<p class='muted'>当前没有待审消息举报。</p>");
    foreach (var report in messageReports)
    {
        html.Append("<article><div class='row'><strong>消息举报 #").Append(report.Id).Append(" · ").Append(H(report.BottleNo)).Append("</strong><span>发送者 ").Append(report.SenderUserId).Append(" · 举报者 ").Append(report.ReporterUserId).Append(" · ").Append(H(report.Reason)).Append("</span></div><p>").Append(H(report.Content)).Append("</p><div class='actions'><form method='post' action='/admin/message-report/resolve'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(report.Id).Append("'><input type='hidden' name='deleteMessage' value='true'><button class='danger'>删除消息</button></form><form method='post' action='/admin/message-report/resolve'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(report.Id).Append("'><input type='hidden' name='deleteMessage' value='false'><button>保留消息</button></form></div></article>");
    }
    QueuePages(html, "messagePage", messageReports.Count, 50, "消息举报");
    html.AppendLine("</section><section><h2>接龙段落举报</h2>");
    var segmentPage = pages["storyPage"];
    var blindQueuePage = pages["blindPage"];
    var segmentReports = await store.ListSegmentReportsAsync(50, ct, Application.Common.Paging.Offset(segmentPage, 50));
    if (segmentReports.Count == 0) html.AppendLine("<p>暂无待审接龙段落。</p>");
    foreach (var report in segmentReports)
    {
        html.Append("<article><p>举报 #").Append(report.Id).Append(" · 接龙 ").Append(report.BottleId)
            .Append(" · 第 ").Append(report.Sequence).Append(" 段 · 作者 ").Append(report.AuthorUserId)
            .Append(" · 举报者 ").Append(report.ReporterUserId).Append(" · ").Append(H(report.Reason))
            .Append("</p><p>").Append(H(report.Content)).Append("</p>")
            .Append("<details><summary>查看完整接龙</summary><pre>").Append(H(report.FullStory)).Append("</pre></details>");
        foreach (var delete in new[] { false, true })
            html.Append("<form method='post' action='/admin/story-report/resolve'>").Append(Token(token)).Append(AdminReauthInput())
                .Append("<input type='hidden' name='id' value='").Append(report.Id)
                .Append("'><input type='hidden' name='delete' value='").Append(delete ? "true" : "false")
                .Append("'><input type='hidden' name='revision' value='").Append(H(report.Revision))
                .Append("'><button>").Append(delete ? "删除整条接龙" : "保留此段").Append("</button></form>");
        html.Append("</article>");
    }
    QueuePages(html, "storyPage", segmentReports.Count, 50, "接龙");
    html.AppendLine("</section><section><h2>图片判重复核队列</h2>");
    var photoQueue = await service.ListPhotoReviewQueueAsync(pages["photoPage"], 50, ct);
    if (photoQueue.Count == 0) html.AppendLine("<p class='muted'>图片复核队列为空。</p>");
    foreach (var photo in photoQueue)
    {
        html.Append("<article><div class='row'><strong>").Append(H(photo.BottleNo)).Append(" · ").Append(photo.Status == "Duplicate" ? "高置信重复" : "相似图片待确认").Append("</strong><span>作者 ").Append(photo.AuthorUserId).Append(" · ").Append(H(photo.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</span></div><img class='photo-preview' loading='lazy' src='/admin/photo/").Append(photo.BottleId).Append("' alt='待审核图片'><p>瓶子当前不会公开，也未发放捞取次数。</p><div class='actions'>");
        if (photo.Status == "Quarantined")
            html.Append("<form method='post' action='/admin/photo/resolve'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(photo.BottleId).Append("'><input type='hidden' name='publish' value='true'><button>确认后公开</button></form>");
        html.Append("<form method='post' action='/admin/photo/resolve'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(photo.BottleId).Append("'><input type='hidden' name='publish' value='false'><button class='danger'>删除隔离项</button></form></div></article>");
    }
    QueuePages(html, "photoPage", photoQueue.Count, 50, "图片复核");
    html.AppendLine("</section><section><h2>盲盒交换内测</h2>");
    var blindEnabled = blindOptions.Enabled;
    var blindInviteCount = await store.CountInvitesAsync(ct);
    var moderatorExchanges = await store.GetModeratorBlindExchangesAsync(moderatorIds, ct);
    if (moderatorExchanges > 0)
        html.Append("<p role='alert'>审核管理员参与了 ").Append(moderatorExchanges)
            .AppendLine(" 个未结束的盲盒交换。请核对邀请名单并撤销对应邀请；照片交付已暂停。</p>");
    if (stats.UncertainBlindExchanges > 0)
        html.Append("<p role='alert'>盲盒投递结果待人工核查：").Append(stats.UncertainBlindExchanges).AppendLine("。请在盲盒管理区处理，不会自动重发。</p>");
    var expiredCopies = await store.ListExpiredReviewCopiesAsync(DateTimeOffset.UtcNow, ct);
    foreach (var copy in expiredCopies)
    {
        html.Append("<article><p role='alert'>审核副本清理超期：聊天 ").Append(copy.ChatId)
            .Append("，消息 ").Append(copy.MessageId).Append("。请审核员先手动确认清理。</p>")
            .Append("<form method='post' action='/admin/blind/copy-cleaned'>").Append(Token(token))
            .Append("<input type='hidden' name='id' value='").Append(copy.Id)
            .Append("'><label><input type='checkbox' name='confirmed' value='yes' required> 已确认人工清理</label>").Append(AdminReauthInput()).AppendLine("<button>记录清理完成</button></form></article>");
    }
    html.Append("<p>功能状态：").Append(blindEnabled ? "启用（邀请制，最多 50 人）" : "关闭（默认）").Append(" · 累计邀请人数（含已撤销） ").Append(blindInviteCount).AppendLine("/50</p>");
    if (blindEnabled) html.Append("<form method='post' action='/admin/blind/invite'>").Append(Token(token)).Append("<label>邀请 Telegram 用户 ID <input name='userId' inputmode='numeric' required></label>").Append(AdminReauthInput()).AppendLine("<button>添加邀请</button></form>");
    if (blindEnabled || blindInviteCount > 0)
    {
        foreach (var invite in await store.ListInvitesAsync(ct))
        {
            html.Append("<p>邀请用户 ").Append(invite.UserId);
            if (invite.RevokedAtUtc is not null) html.Append("（已撤销）</p>");
            else html.Append("</p><form method='post' action='/admin/blind/revoke'>").Append(Token(token))
                .Append("<input type='hidden' name='userId' value='").Append(invite.UserId)
                .Append("'>").Append(AdminReauthInput()).AppendLine("<button class='danger'>撤销邀请并关闭未完成交换</button></form>");
        }
    }
    if (blindEnabled)
    {
        foreach (var closed in await store.ListResettableExchangesAsync(ct))
        {
            html.Append("<article><p>已关闭交换 ").Append(closed.Id).Append(" · ").Append(H(closed.Status))
                .Append("</p><form method='post' action='/admin/blind/reset'>").Append(Token(token))
                .Append("<input type='hidden' name='exchangeId' value='").Append(closed.Id)
                .Append("'><label><input type='checkbox' name='deliveryChecked' value='yes' required>已核查双方实际收取情况</label>").Append(AdminReauthInput()).AppendLine("<button>释放配对，要求重新同意</button></form></article>");
        }
    }
    var canReviewBlind = blindOptions.CanUseWebReview(context.User.Identity?.Name);
    var uploadAttempts = await store.ListReviewUploadAttemptsAsync(ct, Application.Common.Paging.Offset(pages["uploadPage"], 50));
    foreach (var attempt in uploadAttempts)
    {
        html.Append("<article><p>盲盒审核发送待核查 #").Append(attempt.Id)
            .Append(" · 交换 ").Append(attempt.ExchangeId).Append(" · 审核员 ").Append(attempt.ReviewerId)
            .Append(" · 提交者 ").Append(attempt.UserId)
            .Append("</p><form method='post' action='/admin/blind/upload-resolve'>").Append(Token(token))
            .Append("<input type='hidden' name='id' value='").Append(attempt.Id)
            .Append("'><label><input type='checkbox' name='checked' value='yes' required> 已核查并清理 Telegram 审核副本</label>").Append(AdminReauthInput()).Append("<button>解除发送锁定</button></form></article>");
    }
    QueuePages(html, "uploadPage", uploadAttempts.Count, 50, "发送核查");
    if (blindEnabled && !canReviewBlind)
        html.AppendLine("<p>网页照片审核仅对绑定的专用审核账号开放。</p>");
    var blindQueue = canReviewBlind
        ? await store.ListReviewQueueAsync(50, ct, blindOptions.WebReviewerTelegramUserId, Application.Common.Paging.Offset(blindQueuePage, 50)) : [];
    if (blindQueue.Count == 0) html.AppendLine("<p class='muted'>盲盒照片待审队列为空。</p>");
    foreach (var item in blindQueue)
    {
        html.Append("<article><div class='row'><strong>受邀内测照片</strong><span>用户 ").Append(item.UserId)
            .Append(" / 配对用户 ").Append(item.PartnerUserId).Append(" · ")
            .Append(H(item.SubmittedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'")))
            .Append("</span></div><img class='photo-preview' loading='lazy' src='/admin/blind-photo/")
            .Append(item.ExchangeId).Append('/').Append(item.UserId)
            .Append("' alt='盲盒待审照片'><p>无法确认任何安全条件时应拒绝，不要索取额外敏感照片。</p><div class='actions'><form method='post' action='/admin/blind/review'>")
            .Append(Token(token)).Append("<input type='hidden' name='exchangeId' value='").Append(item.ExchangeId)
            .Append("'><input type='hidden' name='userId' value='").Append(item.UserId)
            .Append("'><input type='hidden' name='approve' value='true'>")
            .Append("<label><input type='checkbox' name='ordinary' value='yes' required> 普通档</label>")
            .Append("<label><input type='checkbox' name='own' value='yes' required> 本人照片</label>")
            .Append("<label><input type='checkbox' name='adult' value='yes' required> 已成年</label>")
            .Append("<label><input type='checkbox' name='consent' value='yes' required> 自愿同意且无风险疑点</label>")
            .Append(AdminReauthInput()).Append("<button>批准</button></form><form method='post' action='/admin/blind/review'>")
            .Append(Token(token)).Append("<input type='hidden' name='exchangeId' value='").Append(item.ExchangeId)
            .Append("'><input type='hidden' name='userId' value='").Append(item.UserId)
            .Append("'><input type='hidden' name='approve' value='false'>").Append(AdminReauthInput()).Append("<button class='danger'>拒绝并关闭交换</button></form></div></article>");
    }
    QueuePages(html, "blindPage", blindQueue.Count, 50, "盲盒");
    html.AppendLine("<h3>盲盒风险举报</h3>");
    var blindReports = await store.ListReportsAsync(50, ct, Application.Common.Paging.Offset(pages["riskPage"], 50));
    if (blindReports.Count == 0) html.AppendLine("<p class='muted'>暂无待处理风险举报。</p>");
    foreach (var report in blindReports)
    {
        html.Append("<article><p>举报 #").Append(report.Id).Append(" · 交换 ").Append(report.ExchangeId)
            .Append(" · 举报人 ").Append(report.ReporterUserId).Append(" · ").Append(H(report.Reason))
            .Append("</p><p>照片引用已清理，请按风险流程跟进，不要索取照片。</p><form method='post' action='/admin/blind/report-resolve'>")
            .Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(report.Id)
            .Append("'><input type='hidden' name='reason' value='").Append(H(report.Reason))
            .Append("'>").Append(AdminReauthInput()).Append("<button>标记已处理</button></form></article>");
    }
    QueuePages(html, "riskPage", blindReports.Count, 50, "风险");
    html.AppendLine("</section><section><h2>用户反馈</h2>");
    var feedbackItems = await service.ListFeedbackAsync(pages["feedbackPage"], 50, false, ct);
    if (feedbackItems.Count == 0) html.AppendLine("<p class='muted'>暂无用户反馈。</p>");
    foreach (var feedback in feedbackItems)
    {
        html.Append("<article><div class='row'><strong>#").Append(feedback.Id).Append(" · ").Append(feedback.IsResolved ? "已处理" : "待处理").Append("</strong><span>用户 ").Append(feedback.UserId).Append(" · ").Append(H(feedback.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append(" · ").Append(H(feedback.Category)).Append("</span></div><p>").Append(H(feedback.Content)).Append("</p>");
        if (!feedback.IsResolved) html.Append("<form method='post' action='/admin/feedback/resolve'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='id' value='").Append(feedback.Id).AppendLine("'><button>标记已处理</button></form>");
        html.AppendLine("</article>");
    }
    QueuePages(html, "feedbackPage", feedbackItems.Count, 50, "反馈");
    html.AppendLine("</section>");
    if (user is > 0)
    {
        var profile = await service.GetUserAsync(user.Value, ct);
        html.Append("<section><h2>用户 ").Append(profile.UserId).AppendLine("</h2><p>活跃瓶子 ").Append(profile.ActiveBottleCount).Append(" · 被举报人数 ").Append(profile.ReportCount).Append(" · 被拉黑人数 ").Append(profile.BlockCount).Append(" · ").Append(profile.BannedUntilUtc is { } until && until > DateTimeOffset.UtcNow ? $"封禁至 {H(until.ToString("u"))}" : "未封禁").AppendLine("</p><div class='actions'><form method='post' action='/admin/user/ban'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='userId' value='").Append(profile.UserId).AppendLine("'><input type='number' name='days' min='1' max='3650' value='14'><input name='reason' placeholder='封禁原因'><button>封禁</button></form><form method='post' action='/admin/user/unban'>").Append(Token(token)).Append(AdminReauthInput()).Append("<input type='hidden' name='userId' value='").Append(profile.UserId).AppendLine("'><button>解除封禁</button></form></div></section>");
    }
    var audit = await service.ListAuditAsync(20, ct);
    html.AppendLine("<section><h2>最近管理操作</h2><div class='table-wrap'><table><thead><tr><th>时间</th><th>管理员</th><th>操作</th><th>目标</th><th>说明</th></tr></thead><tbody>");
    foreach (var entry in audit) html.Append("<tr><td>").Append(H(entry.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"))).Append("</td><td>").Append(entry.AdminUserId).Append("</td><td>").Append(H(entry.Action)).Append("</td><td>").Append(H(entry.Target)).Append("</td><td>").Append(H(entry.Details)).AppendLine("</td></tr>");
    html.AppendLine("</tbody></table></div></section></main>").Append(PageEnd());
    return Results.Content(html.ToString(), "text/html; charset=utf-8");
});

admin.MapPost("/feedback-notice/requeue", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0) return Results.BadRequest();
    var action = form["action"].ToString();
    if (action is not ("requeue" or "dismiss")) return Results.BadRequest();
    var changed = action == "dismiss"
        ? await store.DismissFailedNoticeAsync("feedback", id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct)
        : await store.RequeueFeedbackNoticeAsync(id, moderatorIds, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct);
    if (!changed)
        return Results.Conflict("反馈已处理或接收者不在当前管理员配置中。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/activity-notice/recover", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    var action = form["action"].ToString();
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0 || action is not ("requeue" or "dismiss")) return Results.BadRequest();
    if (!await store.RecoverActivityNoticeAsync(id, action == "dismiss", AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct))
        return Results.Conflict("通知已处理或不存在。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/conversation-notice/requeue", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0) return Results.BadRequest();
    var action = form["action"].ToString();
    if (action is not ("requeue" or "dismiss")) return Results.BadRequest();
    var changed = action == "dismiss"
        ? await store.DismissConversationDeliveryAsync(id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct)
        : await store.RequeueConversationDeliveryAsync(id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct);
    if (!changed)
        return Results.Conflict("通知已失效或不再符合投递条件。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/story-notice/requeue", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0) return Results.BadRequest();
    var action = form["action"].ToString();
    if (action is not ("requeue" or "dismiss")) return Results.BadRequest();
    var changed = action == "dismiss"
        ? await store.DismissFailedNoticeAsync("story", id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct)
        : await store.RequeueStoryNoticeAsync(id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct);
    if (!changed)
        return Results.Conflict("通知已失效或不再符合投递条件。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/blind/notice-requeue", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0) return Results.BadRequest();
    var action = form["action"].ToString();
    var kind = form["kind"].ToString();
    if (action is not ("requeue" or "dismiss") || kind is not ("pair" or "review" or "portal") ||
        (kind == "portal" && action == "dismiss")) return Results.BadRequest();
    var changed = action == "dismiss"
        ? await store.DismissFailedNoticeAsync(kind, id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct)
        : await store.RequeueBlindNoticeAsync(kind, id, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct);
    if (!changed)
        return Results.Conflict("通知已失效或已处理。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/risk-alert/requeue", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    if (!long.TryParse(form["id"].ToString(), out var id) || id <= 0) return Results.BadRequest();
    if (!await store.RequeueRiskAlertAsync(form["kind"].ToString(), id, moderatorIds, AdminAuditId(context), actor, stamp, DateTimeOffset.UtcNow, ct))
        return Results.Conflict("告警已处理、存在重复任务或接收者不在当前配置中。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/accounts/change", async (HttpContext context, SqliteStore store, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    const long maxAccountBodyBytes = 8192;
    if (context.Request.ContentLength > maxAccountBodyBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    var bodyLimit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = maxAccountBodyBytes;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest();
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var current = await store.FindWebAdminAsync(actor, ct);
    if (current is null || !current.Enabled || current.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), current.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    var target = form["username"].ToString();
    var action = form["action"].ToString();
    string? hash = null;
    if (action is "create" or "reset")
    {
        var password = form["password"].ToString();
        if (password.Length is < 16 or > 256) return Results.BadRequest("密码长度须为 16 至 256 字符。");
        hash = WebAdminPasswords.Hash(password);
    }
    if (!await store.ChangeWebAdminAsync(actor, stamp, target, action, hash, ct))
        return Results.BadRequest("操作失败：账号无效、重复、会话已失效或不能停用最后一个账号。");
    return Results.Redirect("/admin");
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));

admin.MapPost("/bottle/delete", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["id"], out var id)) return Results.BadRequest("Invalid bottle id");
    try { await service.DeleteBottleAsync(AdminAuditId(context), id, ct); }
    catch (InvalidOperationException ex) { return Results.Conflict(H(ex.Message)); }
    return Results.Redirect("/admin");
});
admin.MapPost("/report/review", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["bottleId"], out var bottleId) || !long.TryParse(form["authorId"], out var authorId) ||
        !int.TryParse(form["revision"], out var revision) || revision <= 0) return Results.BadRequest("Invalid report");
    try { await service.ReviewReportAsync(AdminAuditId(context), bottleId, authorId, ct, revision); }
    catch (InvalidOperationException ex) { return Results.Conflict(H(ex.Message)); }
    return Results.Redirect("/admin");
});
admin.MapPost("/photo/resolve", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["id"], out var id) || !bool.TryParse(form["publish"], out var publish)) return Results.BadRequest("Invalid photo bottle");
    try { await service.ResolvePhotoBottleAsync(AdminAuditId(context), id, publish, ct); }
    catch (InvalidOperationException) { return Results.Conflict("图片不可放行或已处理，请刷新队列。"); }
    return Results.Redirect("/admin");
});
admin.MapPost("/story-report/resolve", async (HttpContext context, IStoryRepository stories, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["id"], out var id) || !bool.TryParse(form["delete"], out var delete)) return Results.BadRequest();
    var adminId = AdminAuditId(context);
    if (!await stories.ResolveSegmentReportAsync(id, adminId, delete, DateTimeOffset.UtcNow, ct, form["revision"].ToString()))
        return Results.Conflict("接龙或举报已变化，请刷新后重新审核。");
    return Results.Redirect("/admin");
});

admin.MapPost("/blind/upload-resolve", async (HttpContext context, IBlindExchangeRepository blind, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["id"], out var id) || form["checked"] != "yes") return Results.BadRequest();
    if (!await blind.ResolveReviewUploadAttemptAsync(id, AdminAuditId(context), DateTimeOffset.UtcNow, ct)) return Results.Conflict();
    return Results.Redirect("/admin");
});

admin.MapPost("/blind/copy-cleaned", async (HttpContext context, IBlindExchangeRepository blind, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["id"], out var id) || id <= 0 || form["confirmed"] != "yes") return Results.BadRequest();
    if (!await blind.AcknowledgeReviewCopyCleanupAsync(id, AdminAuditId(context), DateTimeOffset.UtcNow, ct)) return Results.Conflict();
    return Results.Redirect("/admin");
});

admin.MapPost("/blind/report-resolve", async (HttpContext context, IBlindExchangeRepository blind, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["id"], out var id)) return Results.BadRequest("Invalid report");
    if (!await blind.ResolveReportAsync(id, AdminAuditId(context), DateTimeOffset.UtcNow, ct, form["reason"].ToString())) return Results.Conflict("Report changed or already reviewed.");
    return Results.Redirect("/admin");
});
admin.MapPost("/blind/revoke", async (HttpContext context, BlindExchangeService blind, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["userId"], out var userId) || userId <= 0) return Results.BadRequest();
    try
    {
        await blind.RevokeInviteAsync(AdminAuditId(context), userId, ct);
        await service.RecordAsync(AdminAuditId(context), "blind.invite.revoke", userId.ToString(), "撤销盲盒邀请", ct);
    }
    catch (InvalidOperationException ex) { return Results.BadRequest(ex.Message); }
    return Results.Redirect("/admin");
});

admin.MapPost("/blind/invite", async (HttpContext context, BlindExchangeService blind, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    if (!blindOptions.Enabled) return Results.Conflict("Blind exchange is disabled.");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["userId"], out var userId) || userId <= 0) return Results.BadRequest("Invalid user id");
    try
    {
        await blind.InviteAsync(AdminAuditId(context), userId, ct);
        await service.RecordAsync(AdminAuditId(context), "blind.invite", userId.ToString(), "50 人邀请制内测", ct);
        return Results.Redirect("/admin");
    }
    catch (InvalidOperationException ex) { return Results.BadRequest(H(ex.Message)); }
});
admin.MapPost("/blind/reset", async (HttpContext context, BlindExchangeService blind, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    if (!blindOptions.Enabled) return Results.Conflict("Blind exchange is disabled.");
    var form = await context.Request.ReadFormAsync(ct);
    if (!Guid.TryParse(form["exchangeId"], out var id)) return Results.BadRequest("Invalid exchange");
    if (form["deliveryChecked"] != "yes") return Results.BadRequest("Delivery review confirmation required.");
    try
    {
        await blind.ResetClosedExchangeAsync(id, AdminAuditId(context), form["deliveryChecked"] == "yes", ct);
        await service.RecordAsync(AdminAuditId(context), "blind.reset", id.ToString("D"), "释放配对，要求重新同意", ct);
        return Results.Redirect("/admin");
    }
    catch (InvalidOperationException ex) { return Results.Conflict(H(ex.Message)); }
});
admin.MapPost("/blind/review", async (HttpContext context, IBlindExchangeRepository blind, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    if (!blindOptions.Enabled) return Results.Conflict("Web blind review is disabled.");
    if (!blindOptions.CanUseWebReview(context.User.Identity?.Name)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    var form = await context.Request.ReadFormAsync(ct);
    if (!Guid.TryParse(form["exchangeId"], out var exchangeId) || !long.TryParse(form["userId"], out var userId) || !bool.TryParse(form["approve"], out var approve)) return Results.BadRequest("Invalid blind review");
    if (approve && new[] { "ordinary", "own", "adult", "consent" }.Any(key => form[key].ToString() != "yes"))
        return Results.BadRequest("All current safety review confirmations are required.");
    var actor = AdminAuditId(context);
    var challenge = approve ? await blind.GetReviewApprovalAsync(actor, exchangeId, userId, DateTimeOffset.UtcNow, ct) : null;
    if (approve && challenge is null) return Results.BadRequest("Preview the photo before approving.");
    if (!await blind.ReviewPhotoAsync(actor, exchangeId, userId, approve, DateTimeOffset.UtcNow, ct, blindOptions.WebReviewerTelegramUserId, challenge,
        approve ? BlindReviewChecks.Required : BlindReviewChecks.None)) return Results.Conflict("Blind photo already reviewed, expired, or reviewer is a participant.");
    return Results.Redirect("/admin");
});
admin.MapPost("/message-report/resolve", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync(ct);
    if (!long.TryParse(form["id"], out var id) || !bool.TryParse(form["deleteMessage"], out var deleteMessage)) return Results.BadRequest("Invalid message report");
    try { await service.ResolveConversationReportAsync(AdminAuditId(context), id, deleteMessage, ct); }
    catch (InvalidOperationException ex) { return Results.Conflict(H(ex.Message)); }
    return Results.Redirect("/admin");
});
admin.MapPost("/feedback/resolve", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!long.TryParse(form["id"], out var id)) return Results.BadRequest("Invalid feedback id");
    try { await service.ResolveFeedbackAsync(AdminAuditId(context), id, ct); }
    catch (InvalidOperationException ex) { return Results.Conflict(H(ex.Message)); }
    return Results.Redirect("/admin");
});
admin.MapPost("/user/ban", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!long.TryParse(form["userId"], out var id) || !int.TryParse(form["days"], out var days)) return Results.BadRequest("Invalid user or duration");
    var reason = form["reason"].ToString();
    reason = $"{reason}（网页管理员：{context.User.Identity?.Name}）";
    await service.BanUserAsync(AdminAuditId(context), id, days, reason, ct);
    return Results.Redirect($"/admin?user={id}");
});
admin.MapPost("/user/unban", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (await RequireAdminReauthAsync(context, ct) is { } denied) return denied;
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!long.TryParse(form["userId"], out var id)) return Results.BadRequest("Invalid user id");
    await service.UnbanUserAsync(AdminAuditId(context), id, ct);
    return Results.Redirect($"/admin?user={id}");
});
admin.MapPost("/logout", async (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery) =>
{
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    await context.SignOutAsync();
    return Results.Redirect("/admin/login");
});

app.Run();

static HashSet<IPAddress> ReadIps(string[]? values)
{
    var result = new HashSet<IPAddress>();
    foreach (var value in values ?? [])
    {
        if (!IPAddress.TryParse(value, out var ip)) throw new InvalidOperationException($"Invalid IP address in configuration: {value}");
        result.Add(ip);
        result.Add(ip.MapToIPv6());
    }
    return result;
}
static IPAddress? NormalizeIp(IPAddress? ip) => ip?.MapToIPv6();
static long AdminAuditId(HttpContext context)
    => long.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) && id < 0
        ? id
        : throw new InvalidOperationException("Authenticated admin audit identity is missing.");
static async Task<bool> HasValidAntiforgeryAsync(HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
{
    try { await antiforgery.ValidateRequestAsync(context); return true; }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException) { return false; }
}
static async Task<IResult?> RequireAdminReauthAsync(HttpContext context, CancellationToken ct)
{
    if (context.Request.ContentLength > 8192) return Results.StatusCode(413);
    var limit = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = 8192;
    var antiforgery = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>();
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var actor = context.User.Identity?.Name;
    var stamp = context.User.FindFirstValue("credential_version");
    if (actor is null || stamp is null) return Results.Unauthorized();
    var store = context.RequestServices.GetRequiredService<SqliteStore>();
    if (!await store.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-reauth", DateTimeOffset.UtcNow, 30, TimeSpan.FromMinutes(15), ct))
        return Results.StatusCode(429);
    var form = await context.Request.ReadFormAsync(ct);
    var account = await store.FindWebAdminAsync(actor, ct);
    if (account is null || !account.Enabled || account.SecurityStamp != stamp ||
        !WebAdminPasswords.Verify(form["currentPassword"].ToString(), account.PasswordHash))
        return Results.BadRequest("当前管理员密码验证失败。");
    return null;
}
static async Task<bool> AllowAdminPhotoPreviewAsync(HttpContext context, CancellationToken ct)
{
    var actor = context.User.Identity?.Name;
    if (string.IsNullOrWhiteSpace(actor)) return false;
    var limits = context.RequestServices.GetRequiredService<IUserRateLimitRepository>();
    return await limits.TryAcquireAsync(RateLimitKey.From("web-admin:" + actor), "admin-photo-preview",
        DateTimeOffset.UtcNow, 60, TimeSpan.FromMinutes(15), ct);
}

static string H(string? value) => HtmlEncoder.Default.Encode(value ?? "");
static string Token(string token) => $"<input type='hidden' name='__RequestVerificationToken' value='{H(token)}'>";
static string AdminReauthInput() => "<label>当前密码<input type='password' name='currentPassword' maxlength='256' autocomplete='current-password' required></label>";
static string Metric(string label, int value) => $"<article class='metric'><span>{H(label)}</span><strong>{value}</strong></article>";
static string MetricText(string label, string value) => $"<article class='metric'><span>{H(label)}</span><strong>{H(value)}</strong></article>";
static string LoginPage(string token, string? error, TurnstileSettings settings)
{
    var widget = settings.Enabled
        ? $"<div class='cf-turnstile' data-sitekey='{H(settings.SiteKey)}' data-action='admin_login'></div>"
        : "";
    var script = settings.Enabled ? "<script src='https://challenges.cloudflare.com/turnstile/v0/api.js' async defer></script>" : "";
    return PageStart("管理员登录") + $"<main class='login'><h1>管理员登录</h1>{(error is null ? "" : $"<p class='error'>{H(error)}</p>")}<form method='post' action='/admin/login'>{Token(token)}<label>用户名<input name='username' autocomplete='username' required></label><label>密码<input type='password' name='password' autocomplete='current-password' required></label>{widget}<button>登录</button></form></main>" + script + PageEnd();
}
static string PageStart(string title) => $"<!doctype html><html lang='zh-CN'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>{H(title)}</title><style>body{{margin:0;background:#f4f6f8;color:#202a33;font:15px/1.5 system-ui,'Microsoft YaHei',sans-serif}}header{{height:56px;padding:0 24px;background:#fff;border-bottom:1px solid #d8dee4;display:flex;align-items:center;gap:20px}}header strong{{font-size:18px}}header span{{margin-left:auto;color:#58636e}}main{{max-width:1100px;margin:24px auto;padding:0 18px}}section{{padding:18px 0;border-bottom:1px solid #d8dee4}}h2{{font-size:18px;margin:0 0 14px}}.metrics{{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:16px;padding-top:0}}.metric{{background:#fff;border:1px solid #d8dee4;padding:14px;display:flex;justify-content:space-between;align-items:center}}.metric strong{{font-size:24px}}form{{display:inline-flex;gap:8px;align-items:center}}input{{padding:8px 10px;border:1px solid #aab4be;border-radius:4px;font:inherit;max-width:100%}}button{{padding:8px 12px;border:1px solid #59636e;background:#fff;color:#202a33;border-radius:4px;font:inherit;cursor:pointer}}button:hover{{background:#edf2f6}}button.danger{{color:#a12020;border-color:#c25353}}article{{padding:14px 0;border-bottom:1px solid #e1e5e9}}article p{{white-space:pre-wrap;overflow-wrap:anywhere}}.photo-preview{{display:block;max-width:min(100%,480px);max-height:480px;object-fit:contain;margin:10px 0;background:#e8edf1}}.row,.actions{{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap}}.row span,.muted{{color:#58636e}}.actions{{justify-content:flex-start}}table{{width:100%;border-collapse:collapse;background:#fff}}th,td{{text-align:left;padding:9px;border-bottom:1px solid #e1e5e9;vertical-align:top}}th{{background:#edf1f4}}.table-wrap{{overflow:auto}}td.content{{max-width:400px;white-space:pre-wrap;overflow-wrap:anywhere}}a{{color:#075da8}}.login{{max-width:380px;background:#fff;padding:24px;border:1px solid #d8dee4;margin-top:12vh}}.login form,.login label{{display:flex;flex-direction:column;align-items:stretch;width:100%;gap:8px;margin:10px 0}}.error{{color:#a12020}}@media(max-width:650px){{.metrics{{grid-template-columns:repeat(2,minmax(0,1fr))}}header{{padding:0 12px}}main{{margin:12px auto;padding:0 12px}}}}</style></head><body>";
static string PageEnd() => "</body></html>";
