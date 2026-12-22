using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Application.Administration;
using Application.Bottles.Contracts;
using Application.Common;
using Application.Risk.Contracts;
using Infrastructure.Sqlite;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Telegram.Bot;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Services.AddAntiforgery();
var keyRingPath = builder.Configuration["AdminWeb:KeyRingPath"] ?? "data/keys";
var keyRingDirectory = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, keyRingPath));
Directory.CreateDirectory(keyRingDirectory);
builder.Services.AddDataProtection().SetApplicationName("DriftBottle.Admin").PersistKeysToFileSystem(new DirectoryInfo(keyRingDirectory));
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.LoginPath = "/admin/login";
    options.Cookie.Name = "DriftBottle.Admin";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.SlidingExpiration = true;
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
});
builder.Services.AddAuthorization();

var configuredPath = builder.Configuration["Database:Path"];
var databasePath = string.IsNullOrWhiteSpace(configuredPath)
    ? Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, "..", "Bot", "data", "drift-bottle.db"))
    : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configuredPath));
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
var store = new SqliteStore($"Data Source={databasePath}");
await store.InitializeAsync();
builder.Services.AddSingleton(store);
builder.Services.AddSingleton<IAdminRepository>(store);
builder.Services.AddSingleton<IProductAnalyticsRepository>(store);
builder.Services.AddSingleton<IPhotoBottleRepository>(store);
builder.Services.AddSingleton<IBanRepository>(store);
builder.Services.AddSingleton<IUserRateLimitRepository>(store);
builder.Services.AddSingleton<IDatabaseHealthRepository>(store);
builder.Services.AddSingleton<IClock, Application.Common.SystemClock>();
builder.Services.AddSingleton<AdminService>();

var app = builder.Build();
if (!app.Environment.IsDevelopment()) app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" })).AllowAnonymous();
app.MapGet("/health/ready", async (IDatabaseHealthRepository health, CancellationToken ct) =>
{
    try
    {
        return await health.IsDatabaseReadyAsync(ct)
            ? Results.Ok(new { status = "ready" })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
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
    Results.Content(LoginPage(antiforgery.GetAndStoreTokens(context).RequestToken ?? "", null), "text/html; charset=utf-8"));

app.MapPost("/admin/login", async (HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, IConfiguration config, AdminService service) =>
{
    var limits = context.RequestServices.GetRequiredService<IUserRateLimitRepository>();
    var now = DateTimeOffset.UtcNow;
    var ip = context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown";
    var ipKey = RateLimitKey.From(ip);
    if (!await limits.TryAcquireAsync(ipKey, "admin-login-ip", now, 10, TimeSpan.FromMinutes(15), context.RequestAborted))
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    var username = config["AdminWeb:Username"] ?? "";
    var password = config["AdminWeb:Password"] ?? "";
    var inputUser = form["username"].ToString();
    var inputPassword = form["password"].ToString();
    var normalizedUser = inputUser.Trim().ToUpperInvariant();
    if (!await limits.TryAcquireAsync(RateLimitKey.From(normalizedUser.Length == 0 ? "<empty>" : normalizedUser), "admin-login-user", now, 10, TimeSpan.FromMinutes(15), context.RequestAborted))
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)
        || !FixedEquals(inputUser, username) || !FixedEquals(inputPassword, password))
    {
        await service.RecordAsync(0, "auth.login_failed", ipKey.ToString(System.Globalization.CultureInfo.InvariantCulture), "账号或密码错误", context.RequestAborted);
        var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
        return Results.Content(LoginPage(token, "账号或密码错误；请检查服务端 AdminWeb 配置。"), "text/html; charset=utf-8", statusCode: 401);
    }

    var auditId = AdminAuditIdentity.FromUsername(username);
    await service.RecordAsync(auditId, "auth.login_success", ipKey.ToString(System.Globalization.CultureInfo.InvariantCulture), "管理员登录成功", context.RequestAborted);
    var claims = new[]
    {
        new Claim(ClaimTypes.Name, username),
        new Claim(ClaimTypes.NameIdentifier, auditId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        new Claim(ClaimTypes.Role, "Administrator")
    };
    await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme)));
    return Results.Redirect("/admin");
}).AllowAnonymous().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(16 * 1024));

var admin = app.MapGroup("/admin").RequireAuthorization();
admin.MapGet("/photo/{bottleId:guid}", async (Guid bottleId, HttpContext context, IPhotoBottleRepository photos, CancellationToken ct) =>
{
    context.Response.Headers.CacheControl = "private, no-store";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    var fileId = await photos.GetPendingPhotoFileIdAsync(bottleId, ct);
    if (fileId is null) return Results.NotFound();
    var token = context.RequestServices.GetRequiredService<IConfiguration>()["Telegram:BotToken"];
    if (string.IsNullOrWhiteSpace(token)) return Results.Problem("Telegram Bot token is not configured for photo preview.", statusCode: 503);
    BoundedMemoryStream? imageStream = null;
    try
    {
        var bot = new TelegramBotClient(token);
        var file = await bot.GetFile(fileId, ct);
        if (file.FileSize is > 20 * 1024 * 1024) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        imageStream = new BoundedMemoryStream(20 * 1024 * 1024);
        await bot.DownloadFile(file, imageStream, ct);
        if (imageStream.Length is 0 or > 20 * 1024 * 1024)
        {
            imageStream.Dispose();
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        imageStream.Position = 0;
        var result = Results.File(imageStream, "image/jpeg");
        imageStream = null;
        return result;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
        imageStream?.Dispose();
        throw;
    }
    catch (ImageTooLargeException)
    {
        imageStream?.Dispose();
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }
    catch (Exception ex)
    {
        imageStream?.Dispose();
        app.Logger.LogWarning("Telegram photo preview failed for pending bottle {BottleId} ({ErrorType})", bottleId, ex.GetType().Name);
        return Results.Problem("Unable to load the pending image from Telegram.", statusCode: 502);
    }
});
admin.MapGet("", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, string? q, long? user, CancellationToken ct) =>
{
    var token = antiforgery.GetAndStoreTokens(context).RequestToken ?? "";
    var stats = await service.GetDashboardAsync(ct);
    var product = await service.GetProductAnalyticsAsync(ct);
    var html = new StringBuilder(PageStart("管理员后台"));
    html.AppendLine("<header><strong>漂流瓶管理台</strong><span>管理员：").Append(H(context.User.Identity?.Name)).AppendLine("</span><form method='post' action='/admin/logout'>").Append(Token(token)).AppendLine("<button>退出</button></form></header>");
    html.AppendLine("<main><section class='metrics'>").Append(Metric("活跃瓶子", stats.ActiveBottles)).Append(Metric("举报记录", stats.PendingReports)).Append(Metric("当前封禁", stats.ActiveBans)).Append(Metric("用户状态", stats.UsersWithState)).AppendLine("</section>");
    html.AppendLine("<section><h2>内测数据（UTC）</h2><div class='metrics'>")
        .Append(Metric("日活（今日）", product.DailyActiveUsers))
        .Append(Metric("累计注册", product.RegisteredUsers))
        .Append(MetricText("次日留存", $"{product.DayOneRetainedUsers}/{product.DayOneCohortUsers} · {(product.DayOneCohortUsers == 0 ? 0 : 100d * product.DayOneRetainedUsers / product.DayOneCohortUsers):0.0}%"))
        .Append(MetricText("7 日留存", $"{product.DaySevenRetainedUsers}/{product.DaySevenCohortUsers} · {(product.DaySevenCohortUsers == 0 ? 0 : 100d * product.DaySevenRetainedUsers / product.DaySevenCohortUsers):0.0}%"))
        .Append(MetricText("近 7 日人均捞取", product.AveragePickupsPerActiveUser.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))
        .Append(MetricText("近 7 日人均发布", product.AveragePublishesPerActiveUser.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)))
        .Append(MetricText("捞后回复率", $"{product.ReplyRatePercent:0.0}%"))
        .Append(MetricText("瓶子举报率", $"{product.ReportRatePercent:0.0}%"))
        .Append(MetricText("通知后查看轨迹", $"{product.EngagementTimelineOpeners}/{product.EngagementNotificationRecipients} · {product.EngagementTimelineOpenRatePercent:0.0}%"))
        .AppendLine("</div><p class='muted'>留存按注册 UTC 日统计；D1/D7 仅计入已成熟 cohort，展示最近 30 日 cohort。人均按近 7 日活跃用户计算；捞后回复率按近 30 日且已满 7 天的捞取计算。通知打开率按近 30 日收到互动通知的去重作者计算。历史用户不会回填注册时间。</p></section>");
    html.AppendLine("<section><h2>瓶子检索</h2><form method='get'><input name='q' placeholder='瓶号、作者 ID 或内容关键词' value='").Append(H(q)).AppendLine("'><button>搜索</button></form>");
    if (!string.IsNullOrWhiteSpace(q))
    {
        var bottles = await service.SearchBottlesAsync(q, 1, 20, ct);
        html.AppendLine("<div class='table-wrap'><table><thead><tr><th>瓶号</th><th>作者</th><th>发布时间</th><th>内容</th><th>状态/操作</th></tr></thead><tbody>");
        foreach (var bottle in bottles)
        {
            html.Append("<tr><td>").Append(H(bottle.BottleNo)).Append("</td><td><a href='/admin?user=").Append(bottle.AuthorUserId).Append("'>").Append(bottle.AuthorUserId).Append("</a></td><td>").Append(H(bottle.CreatedAt.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</td><td class='content'>").Append(H(bottle.Content)).Append("</td><td>").Append(bottle.IsDeleted ? "已删除" : "正常");
            if (!bottle.IsDeleted) html.Append("<form method='post' action='/admin/bottle/delete'>").Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(bottle.Id).Append("'><button class='danger'>删除</button></form>");
            html.AppendLine("</td></tr>");
        }
        html.AppendLine("</tbody></table></div>");
    }
    html.AppendLine("</section><section><h2>举报队列</h2>");
    var reports = await service.ListReportsAsync(1, 20, ct);
    if (reports.Count == 0) html.AppendLine("<p class='muted'>当前没有未删除瓶子的举报。</p>");
    foreach (var report in reports)
    {
        html.Append("<article><div class='row'><strong>").Append(H(report.BottleNo)).Append("</strong><span>作者 <a href='/admin?user=").Append(report.AuthorUserId).Append("'>").Append(report.AuthorUserId).Append("</a> · 举报人 ").Append(report.ReporterUserId).Append(" · ").Append(H(report.ReportedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</span></div><p>").Append(H(report.Content)).Append("</p><div class='actions'><form method='post' action='/admin/bottle/delete'>").Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(report.BottleId).AppendLine("'><button class='danger'>删除瓶子</button></form><form method='post' action='/admin/user/ban'>").Append(Token(token)).Append("<input type='hidden' name='userId' value='").Append(report.AuthorUserId).AppendLine("'><input type='hidden' name='days' value='14'><input type='hidden' name='reason' value='举报审核'><button>封禁作者 14 天</button></form><form method='post' action='/admin/report/review'>").Append(Token(token)).Append("<input type='hidden' name='bottleId' value='").Append(report.BottleId).Append("'><input type='hidden' name='authorId' value='").Append(report.AuthorUserId).AppendLine("'><button>审核通过，保留</button></form></div></article>");
    }
    html.AppendLine("</section><section><h2>图片判重复核队列</h2>");
    var photoQueue = await service.ListPhotoReviewQueueAsync(1, 50, ct);
    if (photoQueue.Count == 0) html.AppendLine("<p class='muted'>图片复核队列为空。</p>");
    foreach (var photo in photoQueue)
    {
        html.Append("<article><div class='row'><strong>").Append(H(photo.BottleNo)).Append(" · ").Append(photo.Status == "Duplicate" ? "高置信重复" : "相似图片待确认").Append("</strong><span>作者 ").Append(photo.AuthorUserId).Append(" · ").Append(H(photo.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append("</span></div><img class='photo-preview' loading='lazy' src='/admin/photo/").Append(photo.BottleId).Append("' alt='待审核图片'><p>瓶子当前不会公开，也未发放捞取次数。</p><div class='actions'><form method='post' action='/admin/photo/resolve'>").Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(photo.BottleId).Append("'><input type='hidden' name='publish' value='true'><button>确认后公开</button></form><form method='post' action='/admin/photo/resolve'>").Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(photo.BottleId).Append("'><input type='hidden' name='publish' value='false'><button class='danger'>删除隔离项</button></form></div></article>");
    }
    html.AppendLine("</section><section><h2>用户反馈</h2>");
    var feedbackItems = await service.ListFeedbackAsync(1, 50, false, ct);
    if (feedbackItems.Count == 0) html.AppendLine("<p class='muted'>暂无用户反馈。</p>");
    foreach (var feedback in feedbackItems)
    {
        html.Append("<article><div class='row'><strong>#").Append(feedback.Id).Append(" · ").Append(feedback.IsResolved ? "已处理" : "待处理").Append("</strong><span>用户 ").Append(feedback.UserId).Append(" · ").Append(H(feedback.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'"))).Append(" · ").Append(H(feedback.Category)).Append("</span></div><p>").Append(H(feedback.Content)).Append("</p>");
        if (!feedback.IsResolved) html.Append("<form method='post' action='/admin/feedback/resolve'>").Append(Token(token)).Append("<input type='hidden' name='id' value='").Append(feedback.Id).AppendLine("'><button>标记已处理</button></form>");
        html.AppendLine("</article>");
    }
    html.AppendLine("</section>");
    if (user is > 0)
    {
        var profile = await service.GetUserAsync(user.Value, ct);
        html.Append("<section><h2>用户 ").Append(profile.UserId).AppendLine("</h2><p>活跃瓶子 ").Append(profile.ActiveBottleCount).Append(" · 被举报人数 ").Append(profile.ReportCount).Append(" · 被拉黑人数 ").Append(profile.BlockCount).Append(" · ").Append(profile.BannedUntilUtc is { } until && until > DateTimeOffset.UtcNow ? $"封禁至 {H(until.ToString("u"))}" : "未封禁").AppendLine("</p><div class='actions'><form method='post' action='/admin/user/ban'>").Append(Token(token)).Append("<input type='hidden' name='userId' value='").Append(profile.UserId).AppendLine("'><input type='number' name='days' min='1' max='3650' value='14'><input name='reason' placeholder='封禁原因'><button>封禁</button></form><form method='post' action='/admin/user/unban'>").Append(Token(token)).Append("<input type='hidden' name='userId' value='").Append(profile.UserId).AppendLine("'><button>解除封禁</button></form></div></section>");
    }
    var audit = await service.ListAuditAsync(20, ct);
    html.AppendLine("<section><h2>最近管理操作</h2><div class='table-wrap'><table><thead><tr><th>时间</th><th>管理员</th><th>操作</th><th>目标</th><th>说明</th></tr></thead><tbody>");
    foreach (var entry in audit) html.Append("<tr><td>").Append(H(entry.CreatedAtUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'"))).Append("</td><td>").Append(entry.AdminUserId).Append("</td><td>").Append(H(entry.Action)).Append("</td><td>").Append(H(entry.Target)).Append("</td><td>").Append(H(entry.Details)).AppendLine("</td></tr>");
    html.AppendLine("</tbody></table></div></section></main>").Append(PageEnd());
    return Results.Content(html.ToString(), "text/html; charset=utf-8");
});

admin.MapPost("/bottle/delete", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["id"], out var id)) return Results.BadRequest("Invalid bottle id");
    await service.DeleteBottleAsync(AdminAuditId(context), id, ct);
    return Results.Redirect("/admin");
});
admin.MapPost("/report/review", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["bottleId"], out var bottleId) || !long.TryParse(form["authorId"], out var authorId)) return Results.BadRequest("Invalid report");
    await service.ReviewReportAsync(AdminAuditId(context), bottleId, authorId, ct);
    return Results.Redirect("/admin");
});
admin.MapPost("/photo/resolve", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!Guid.TryParse(form["id"], out var id) || !bool.TryParse(form["publish"], out var publish)) return Results.BadRequest("Invalid photo bottle");
    await service.ResolvePhotoBottleAsync(AdminAuditId(context), id, publish, ct);
    return Results.Redirect("/admin");
});
admin.MapPost("/feedback/resolve", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
    if (!await HasValidAntiforgeryAsync(context, antiforgery)) return Results.BadRequest("Invalid antiforgery token");
    var form = await context.Request.ReadFormAsync();
    if (!long.TryParse(form["id"], out var id)) return Results.BadRequest("Invalid feedback id");
    await service.ResolveFeedbackAsync(AdminAuditId(context), id, ct);
    return Results.Redirect("/admin");
});
admin.MapPost("/user/ban", async (HttpContext context, AdminService service, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery, CancellationToken ct) =>
{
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

static bool FixedEquals(string left, string right)
    => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
static long AdminAuditId(HttpContext context)
    => long.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id) && id < 0
        ? id
        : throw new InvalidOperationException("Authenticated admin audit identity is missing.");
static async Task<bool> HasValidAntiforgeryAsync(HttpContext context, Microsoft.AspNetCore.Antiforgery.IAntiforgery antiforgery)
{
    try { await antiforgery.ValidateRequestAsync(context); return true; }
    catch (Microsoft.AspNetCore.Antiforgery.AntiforgeryValidationException) { return false; }
}
static string H(string? value) => HtmlEncoder.Default.Encode(value ?? "");
static string Token(string token) => $"<input type='hidden' name='__RequestVerificationToken' value='{H(token)}'>";
static string Metric(string label, int value) => $"<article class='metric'><span>{H(label)}</span><strong>{value}</strong></article>";
static string MetricText(string label, string value) => $"<article class='metric'><span>{H(label)}</span><strong>{H(value)}</strong></article>";
static string LoginPage(string token, string? error) => PageStart("管理员登录") + $"<main class='login'><h1>管理员登录</h1>{(error is null ? "" : $"<p class='error'>{H(error)}</p>")}<form method='post' action='/admin/login'>{Token(token)}<label>用户名<input name='username' autocomplete='username' required></label><label>密码<input type='password' name='password' autocomplete='current-password' required></label><button>登录</button></form></main>" + PageEnd();
static string PageStart(string title) => $"<!doctype html><html lang='zh-CN'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>{H(title)}</title><style>body{{margin:0;background:#f4f6f8;color:#202a33;font:15px/1.5 system-ui,'Microsoft YaHei',sans-serif}}header{{height:56px;padding:0 24px;background:#fff;border-bottom:1px solid #d8dee4;display:flex;align-items:center;gap:20px}}header strong{{font-size:18px}}header span{{margin-left:auto;color:#58636e}}main{{max-width:1100px;margin:24px auto;padding:0 18px}}section{{padding:18px 0;border-bottom:1px solid #d8dee4}}h2{{font-size:18px;margin:0 0 14px}}.metrics{{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:16px;padding-top:0}}.metric{{background:#fff;border:1px solid #d8dee4;padding:14px;display:flex;justify-content:space-between;align-items:center}}.metric strong{{font-size:24px}}form{{display:inline-flex;gap:8px;align-items:center}}input{{padding:8px 10px;border:1px solid #aab4be;border-radius:4px;font:inherit;max-width:100%}}button{{padding:8px 12px;border:1px solid #59636e;background:#fff;color:#202a33;border-radius:4px;font:inherit;cursor:pointer}}button:hover{{background:#edf2f6}}button.danger{{color:#a12020;border-color:#c25353}}article{{padding:14px 0;border-bottom:1px solid #e1e5e9}}article p{{white-space:pre-wrap;overflow-wrap:anywhere}}.photo-preview{{display:block;max-width:min(100%,480px);max-height:480px;object-fit:contain;margin:10px 0;background:#e8edf1}}.row,.actions{{display:flex;justify-content:space-between;align-items:center;gap:12px;flex-wrap:wrap}}.row span,.muted{{color:#58636e}}.actions{{justify-content:flex-start}}table{{width:100%;border-collapse:collapse;background:#fff}}th,td{{text-align:left;padding:9px;border-bottom:1px solid #e1e5e9;vertical-align:top}}th{{background:#edf1f4}}.table-wrap{{overflow:auto}}td.content{{max-width:400px;white-space:pre-wrap;overflow-wrap:anywhere}}a{{color:#075da8}}.login{{max-width:380px;background:#fff;padding:24px;border:1px solid #d8dee4;margin-top:12vh}}.login form,.login label{{display:flex;flex-direction:column;align-items:stretch;width:100%;gap:8px;margin:10px 0}}.error{{color:#a12020}}@media(max-width:650px){{.metrics{{grid-template-columns:repeat(2,minmax(0,1fr))}}header{{padding:0 12px}}main{{margin:12px auto;padding:0 12px}}}}</style></head><body>";
static string PageEnd() => "</body></html>";
