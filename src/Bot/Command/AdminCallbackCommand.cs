using Application.Administration;
using Application.Common;
using Application.BlindExchange;
using Bot.Moderation;
using Bot.Telegram;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class AdminCallbackCommand : ITelegramCallbackCommand
{
    private readonly AdminService _admin;
    private readonly AdminOptions _options;
    private readonly Application.BlindExchange.BlindExchangeService? _blind;
    private readonly Application.Stories.IStoryRepository? _stories;
    private readonly Application.Bottles.Contracts.IPhotoBottleRepository? _photos;

    public AdminCallbackCommand(AdminService admin, IOptions<AdminOptions> options, Application.BlindExchange.BlindExchangeService? blind = null, Application.Stories.IStoryRepository? stories = null, Application.Bottles.Contracts.IPhotoBottleRepository? photos = null)
    {
        _admin = admin;
        _options = options.Value;
        _blind = blind;
        _stories = stories;
        _photos = photos;
    }

    public bool CanHandle(CallbackQuery query) => query.Data?.StartsWith("admin.", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("sd:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("ar2:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("arv:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxcf:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxcf2:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxpr:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxok:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxok2:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxc:", StringComparison.Ordinal) == true
        || query.Data?.StartsWith("bxno:", StringComparison.Ordinal) == true;

    public async Task HandleAsync(ITelegramBotClient bot, CallbackQuery query, CancellationToken ct)
    {
        var adminId = query.From.Id;
        if (!_options.AdminUserIds.Contains(adminId))
        {
            await CallbackAcknowledgement.TryAnswerAsync(bot, query.Id, "无权操作。", showAlert: true, ct: ct);
            return;
        }

        var data = query.Data ?? "";
        var chatId = query.Message?.Chat.Id ?? adminId;
        var queuePage = 1;
        if (data.StartsWith("admin.queue:", StringComparison.Ordinal))
        {
            var parts = data.Split(':');
            if (parts.Length != 3 || !int.TryParse(parts[2], out var parsedPage) ||
                parts[1] is not ("reports" or "photos" or "messages" or "stories" or "feedback" or "blind-reports" or "blind-photos"))
            {
                await CallbackAcknowledgement.TryAnswerAsync(bot, query.Id, "无效的队列页码。", ct: ct);
                return;
            }
            queuePage = Application.Common.Paging.NormalizePage(parsedPage);
            data = parts[1] switch
            {
                "reports" => "admin.reports",
                "photos" => "admin.photos",
                "messages" => "admin.message-reports",
                "feedback" => "admin.feedback",
                "blind-reports" => "admin.blind-reports",
                "blind-photos" => "admin.blind-photos",
                _ => "admin.story-reports"
            };
        }
        try
        {
            await CallbackAcknowledgement.TryAnswerAsync(bot, query.Id, ct: ct);
            if (data is "admin.home" or "admin.search.help")
            {
                await bot.SendMessage(chatId, data == "admin.home" ? "管理员面板" : "请发送：/admin_search <瓶号、用户ID或内容关键词>", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.feedback")
            {
                var feedback = await _admin.ListFeedbackAsync(queuePage, 10, true, ct);
                if (feedback.Count == 0) await bot.SendMessage(chatId, "暂无待处理反馈。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var item in feedback)
                {
                    var content = item.Content.Length > 1600 ? item.Content[..1600] + "…" : item.Content;
                    await bot.SendMessage(chatId, $"反馈 #{item.Id} · {item.Category}\n用户：{item.UserId}\n{item.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC\n\n{content}",
                        replyMarkup: TelegramButtons.AdminFeedback(item.Id), cancellationToken: ct);
                }
                await bot.SendMessage(chatId, $"反馈队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("feedback", queuePage, feedback.Count == 10), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.feedback.resolve:", StringComparison.Ordinal) && long.TryParse(data[23..], out var feedbackId))
            {
                await _admin.ResolveFeedbackAsync(adminId, feedbackId, ct);
                await bot.SendMessage(chatId, "反馈已标记处理，审计已记录。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.dashboard")
            {
                var stats = await _admin.GetDashboardAsync(ct);
                var oldestWait = stats.OldestSevereReportAlertUtc is { } oldest
                    ? $"{Math.Max(0, (DateTimeOffset.UtcNow - oldest).TotalMinutes):0} 分钟"
                    : "无待发送";
                await bot.SendMessage(chatId, $"管理概览\n活跃瓶子：{stats.ActiveBottles}\n待审举报：{stats.PendingReports}\n通知队列待投递：{stats.PendingOutboxDeliveries}\n严重举报通知待发送：{stats.PendingSevereReportAlerts}\n最老告警等待：{oldestWait}\n封禁用户：{stats.ActiveBans}\n有状态记录用户：{stats.UsersWithState}", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.reports")
            {
                var reports = await _admin.ListReportsAsync(queuePage, 5, ct);
                if (reports.Count == 0)
                    await bot.SendMessage(chatId, "目前没有待审举报。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var report in reports)
                {
                    var content = report.Content.Length > 1200 ? report.Content[..1200] + "…" : report.Content;
                    var priority = report.DistinctReporterCount >= 6 ? "优先审核" : "常规审核";
                    await bot.SendMessage(chatId, $"瓶号：{report.BottleNo}\n作者：{report.AuthorUserId}\n不同举报者：{report.DistinctReporterCount}/6（{priority}）\n举报理由：{report.Reasons}\n最近举报：{report.ReportedAtUtc:yyyy-MM-dd HH:mm} UTC\n\n{content}", replyMarkup: TelegramButtons.AdminReport(report.BottleId, report.AuthorUserId, report.Revision), cancellationToken: ct);
                }
                await bot.SendMessage(chatId, $"举报队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("reports", queuePage, reports.Count == 5), cancellationToken: ct);
            }
            else if (data == "admin.photos")
            {
                var photos = await _admin.ListPhotoReviewQueueAsync(queuePage, 10, ct);
                if (photos.Count == 0)
                    await bot.SendMessage(chatId, "图片复核队列为空。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var photo in photos)
                {
                    if (_photos is null) throw new InvalidOperationException("图片审核服务暂不可用。");
                    var verified = await Application.Bottles.PendingPhotoReader.ReadAsync(_photos, photo.BottleId,
                        (fileId, token) => TelegramPhotoReader.ReadAsync(bot, fileId, token), ct);
                    if (verified is null) continue;
                    await using var bytes = new MemoryStream(verified, writable: false);
                    var classification = photo.Status == "Duplicate" ? "机器判定：高置信重复" : "机器判定：相似，需人工确认";
                    await _admin.RecordAsync(adminId, "photo.preview", photo.BottleId.ToString("D"), "Telegram 查看待审照片", ct);
                    var extension = Application.Common.PhotoMediaType.Detect(verified) switch
                    {
                        "image/png" => "png", "image/webp" => "webp", "image/gif" => "gif", _ => "jpg"
                    };
                    await bot.SendDocument(chatId, global::Telegram.Bot.Types.InputFile.FromStream(bytes, "review." + extension),
                        caption: $"瓶号：{photo.BottleNo}\n作者：{photo.AuthorUserId}\n{classification}\n入队：{photo.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC",
                        replyMarkup: TelegramButtons.AdminPhoto(photo.BottleId, photo.Status != "Duplicate"), protectContent: true, cancellationToken: ct);
                }
                await bot.SendMessage(chatId, $"图片队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("photos", queuePage, photos.Count == 10), cancellationToken: ct);
            }
            else if (data == "admin.message-reports")
            {
                var reports = await _admin.ListConversationReportsAsync(queuePage, 10, ct);
                if (reports.Count == 0) await bot.SendMessage(chatId, "目前没有待审消息举报。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var report in reports)
                {
                    var content = report.Content.Length > 1600 ? report.Content[..1600] + "…" : report.Content;
                    await bot.SendMessage(chatId, $"匿名消息举报 #{report.Id}\n瓶号：{report.BottleNo}\n发送者：{report.SenderUserId} · 举报者：{report.ReporterUserId}\n原因：{report.Reason}\n\n{content}", replyMarkup: TelegramButtons.AdminMessageReport(report.Id), cancellationToken: ct);
                }
                await bot.SendMessage(chatId, $"消息举报队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("messages", queuePage, reports.Count == 10), cancellationToken: ct);
            }
            else if (data == "admin.story-reports")
            {
                if (_stories is null) throw new InvalidOperationException("接龙服务不可用。");
                var reports = await _stories.ListSegmentReportsAsync(10, ct, Application.Common.Paging.Offset(queuePage, 10));
                if (reports.Count == 0) await bot.SendMessage(chatId, "暂无接龙段落举报。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var report in reports)
                    await bot.SendMessage(chatId, $"接龙举报 #{report.Id} · 第 {report.Sequence} 段\n作者 {report.AuthorUserId} · 举报者 {report.ReporterUserId}\n原因 {report.Reason}\n\n被举报段：{report.Content}\n\n完整接龙：\n{report.FullStory}",
                        replyMarkup: TelegramButtons.AdminStoryReport(report.Id, report.Revision), cancellationToken: ct);
                await bot.SendMessage(chatId, $"接龙举报队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("stories", queuePage, reports.Count == 10), cancellationToken: ct);
            }
            else if (data.StartsWith("sd:", StringComparison.Ordinal))
            {
                var parts = data.Split(':');
                if (parts.Length != 3 || !long.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) || _stories is null ||
                    !await _stories.ResolveSegmentReportAsync(id, adminId, true, DateTimeOffset.UtcNow, ct, parts[2]))
                    throw new InvalidOperationException("接龙或举报已变化，请刷新队列重新审核。");
                await bot.SendMessage(chatId, "接龙举报已处理。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.story.keep:", StringComparison.Ordinal)
                && long.TryParse(data[(data.LastIndexOf(':') + 1)..], out var storyReportId))
            {
                if (_stories is null || !await _stories.ResolveSegmentReportAsync(storyReportId, adminId, false, DateTimeOffset.UtcNow, ct))
                    throw new InvalidOperationException("举报不存在或已处理。");
                await bot.SendMessage(chatId, "接龙举报已处理。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.blind-reports")
            {
                if (_blind is null) throw new InvalidOperationException("盲盒服务暂不可用。");
                var reports = await _blind.ListReportsAsync(ct, queuePage);
                await bot.SendMessage(chatId, $"盲盒风险举报 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("blind-reports", queuePage, reports.Count == 50), cancellationToken: ct);
                if (reports.Count == 0) await bot.SendMessage(chatId, "暂无盲盒风险举报。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var report in reports)
                    await bot.SendMessage(chatId, $"风险举报 #{report.Id}\n交换：{report.ExchangeId:D}\n举报人：{report.ReporterUserId}\n原因：{report.Reason}\n照片引用已清理，请按风险流程跟进，不要索取照片。",
                        replyMarkup: new global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup(global::Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData("标记已处理", $"admin.bxreport:{report.Id}:{report.Reason}")), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.bxreport:", StringComparison.Ordinal))
            {
                if (_blind is null) throw new InvalidOperationException("盲盒服务暂不可用。");
                var parts = data["admin.bxreport:".Length..].Split(':');
                if (parts.Length != 2 || !long.TryParse(parts[0], out var blindReportId) || parts[1] is not ("minor" or "consent" or "other"))
                    throw new InvalidOperationException("举报按钮已失效，请重新打开队列。");
                await _blind.ResolveReportAsync(blindReportId, adminId, parts[1], ct);
                await bot.SendMessage(chatId, "风险举报已标记处理，审计已记录。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.blind-photos")
            {
                if (_blind is null || !_blind.Enabled) throw new InvalidOperationException("盲盒交换功能当前关闭。");
                var queue = await _blind.ListReviewQueueAsync(adminId, ct, queuePage);
                await bot.SendMessage(chatId, $"盲盒照片队列 · 第 {queuePage} 页", replyMarkup: TelegramButtons.AdminQueuePage("blind-photos", queuePage, queue.Count == 50), cancellationToken: ct);
                if (queue.Count == 0) await bot.SendMessage(chatId, "盲盒照片待审队列为空。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var item in queue)
                {
                    var photo = await _blind.GetReviewPhotoAsync(adminId, item.ExchangeId, item.UserId, ct);
                    if (photo is null) continue;
                    var downloaded = await TelegramPhotoReader.ReadAsync(bot, photo.FileId, ct);
                    await using var bytes = new MemoryStream(downloaded, writable: false);
                    if (!JpegIntegrity.Matches(downloaded, photo.Sha256)) continue;
                    if (await _blind.GetReviewPhotoAsync(adminId, item.ExchangeId, item.UserId, ct) != photo) continue;
                    if (chatId != adminId) throw new InvalidOperationException("请在管理员私聊中审核照片。");
                    var attempt = await _blind.BeginReviewPreviewAsync(item.ExchangeId, item.UserId, adminId, ct);
                    if (attempt is null) continue;
                    bytes.Position = 0;
                    await _admin.RecordAsync(adminId, "blind.photo.preview", item.ExchangeId.ToString("D"),
                        "Telegram 查看盲盒审核照片，提交者 " + item.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                    using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    sendTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                    Message preview;
                    try
                    {
                        preview = await bot.SendDocument(chatId, global::Telegram.Bot.Types.InputFile.FromStream(bytes, "blind-review.jpg"),
                            caption: $"盲盒照片待人工审核\n交换：{item.ExchangeId:D}\n提交用户：{item.UserId}\n配对用户：{item.PartnerUserId}\n提交时间：{item.SubmittedAtUtc:yyyy-MM-dd HH:mm} UTC",
                            replyMarkup: TelegramButtons.AdminBlindPhoto(item.ExchangeId, item.UserId), protectContent: true, cancellationToken: sendTimeout.Token);
                    }
                    catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
                    {
                        await _blind.CancelForbiddenReviewPreviewAsync(attempt.Value, ct);
                        continue;
                    }
                    try
                    {
                        await _blind.FinishReviewPreviewAsync(attempt.Value, preview.Id, ct);
                    }
                    catch
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        try
                        {
                            await bot.DeleteMessage(chatId, preview.Id, timeout.Token);
                            await _blind.CompleteReviewUploadCleanupAsync(attempt.Value, preview.Id, timeout.Token);
                        }
                        catch (Exception) { /* Keep the attempt for manual reconciliation. */ }
                        throw;
                    }
                    await _blind.IssueReviewApprovalAsync(adminId, item.ExchangeId, item.UserId, photo.Sha256, ct);
                }
            }
            else if (data.StartsWith("bxpr:", StringComparison.Ordinal) && data[5..].Split(':') is { Length: 2 } promptParts
                && Guid.TryParse(promptParts[0], out var promptId) && long.TryParse(promptParts[1], out var promptUser))
            {
                if (_blind is null || !_blind.Enabled || chatId != adminId) throw new InvalidOperationException("请在管理员私聊中审核。");
                var token = await _blind.GetReviewApprovalAsync(adminId, promptId, promptUser, ct);
                if (token is null)
                    throw new InvalidOperationException("照片已审核或过期。");
                await bot.SendMessage(chatId, "请核对照片仅为普通档、确为提交者本人且已成年、无非自愿影像迹象。无法确认任何一项时拒绝，不要索取额外敏感照片。",
                    replyMarkup: TelegramButtons.ConfirmBlindReview(promptId, promptUser, token), cancellationToken: ct);
            }
            else if (data.StartsWith("bxc:", StringComparison.Ordinal))
            {
                var parts = data.Split(':');
                var check = parts.Length == 3 ? parts[1] switch
                {
                    "o" => BlindReviewChecks.Ordinary, "p" => BlindReviewChecks.OwnPhoto,
                    "a" => BlindReviewChecks.Adult, "c" => BlindReviewChecks.VoluntaryConsent, _ => BlindReviewChecks.None
                } : BlindReviewChecks.None;
                if (_blind is null || parts.Length != 3 || chatId != adminId ||
                    await _blind.RecordReviewCheckAsync(adminId, parts[2], check, ct) is not { } checks)
                    throw new InvalidOperationException("审核确认无效、顺序错误或已过期，请重新打开照片。");
                await bot.SendMessage(chatId, "已记录本项确认，请继续核对下一项。",
                    replyMarkup: TelegramButtons.ConfirmBlindReviewStep(parts[2], checks), cancellationToken: ct);
            }
            else if (data.StartsWith("bxok2:", StringComparison.Ordinal))
            {
                if (_blind is null || chatId != adminId || !await _blind.ApproveWithTokenAsync(adminId, data[6..], ct, BlindReviewChecks.Required))
                    throw new InvalidOperationException("审核凭据已过期或无效，请重新核对照片。");
                await bot.SendMessage(chatId, "照片已批准。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("bxok:", StringComparison.Ordinal))
            {
                await bot.SendMessage(chatId, "旧批准按钮已失效，请重新打开审核队列并核对全部安全条件。", cancellationToken: ct);
            }
            else if (data.StartsWith("bxcf:", StringComparison.Ordinal) || data.StartsWith("bxcf2:", StringComparison.Ordinal))
            {
                await bot.SendMessage(chatId, "旧批准按钮已过期，请重新打开盲盒照片审核队列。", cancellationToken: ct);
            }
            else if (data.StartsWith("bxno:", StringComparison.Ordinal)
                && data[(data.IndexOf(':') + 1)..].Split(':') is { Length: 2 } blindParts
                && Guid.TryParse(blindParts[0], out var blindExchangeId) && long.TryParse(blindParts[1], out var blindUserId))
            {
                if (_blind is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                const bool approve = false;
                await _blind.ReviewPhotoAsync(adminId, blindExchangeId, blindUserId, approve, ct);
                await bot.SendMessage(chatId, approve ? "照片已批准。" : "照片已拒绝，交换已关闭。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if ((data.StartsWith("admin.message.delete:", StringComparison.Ordinal) || data.StartsWith("admin.message.retain:", StringComparison.Ordinal)) && long.TryParse(data[(data.IndexOf(':') + 1)..], out var messageReportId))
            {
                var delete = data.StartsWith("admin.message.delete:", StringComparison.Ordinal);
                await _admin.ResolveConversationReportAsync(adminId, messageReportId, delete, ct);
                await bot.SendMessage(chatId, delete ? "已删除数据库中的消息内容并完成审核。" : "已保留消息并完成审核。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.audit")
            {
                var entries = await _admin.ListAuditAsync(10, ct);
                var text = entries.Count == 0 ? "暂无管理操作记录。" : string.Join("\n", entries.Select(x => $"{x.CreatedAtUtc:MM-dd HH:mm} {x.AdminUserId}: {x.Action} {x.Target}"));
                await bot.SendMessage(chatId, text, replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.bottle.delete:", StringComparison.Ordinal) && Guid.TryParse(data[20..], out var bottleId))
            {
                await _admin.DeleteBottleAsync(adminId, bottleId, ct);
                await bot.SendMessage(chatId, "瓶子已删除并写入审计记录。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("ar2:", StringComparison.Ordinal))
            {
                var parts = data[4..].Split(':');
                if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var reviewBottleId) ||
                    !long.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out var authorId) ||
                    !int.TryParse(parts[2], System.Globalization.NumberStyles.HexNumber, null, out var revision))
                    throw new InvalidOperationException("举报操作参数无效。");
                await _admin.ReviewReportAsync(adminId, reviewBottleId, authorId, ct, revision);
                await bot.SendMessage(chatId, "举报已审核，瓶子保留。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("arv:", StringComparison.Ordinal) || data.StartsWith("admin.report.review:", StringComparison.Ordinal))
            {
                await bot.SendMessage(chatId, "旧审核按钮已失效，请重新打开举报队列。", cancellationToken: ct);
            }
            else if (data.StartsWith("admin.photo.release:", StringComparison.Ordinal) && Guid.TryParse(data["admin.photo.release:".Length..], out var releaseBottleId))
            {
                await _admin.ResolvePhotoBottleAsync(adminId, releaseBottleId, true, ct);
                await bot.SendMessage(chatId, "图片瓶子已审核并公开。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.photo.delete:", StringComparison.Ordinal) && Guid.TryParse(data["admin.photo.delete:".Length..], out var deleteBottleId))
            {
                await _admin.ResolvePhotoBottleAsync(adminId, deleteBottleId, false, ct);
                await bot.SendMessage(chatId, "图片瓶子已删除。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data.StartsWith("admin.user.ban14:", StringComparison.Ordinal) && long.TryParse(data[16..], out var userId))
            {
                await _admin.BanUserAsync(adminId, userId, 14, "管理员处理举报", ct);
                await bot.SendMessage(chatId, $"用户 {userId} 已封禁 14 天。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (Bot.Telegram.TransientFailure.Is(ex)) { throw; }
        catch (InvalidOperationException ex)
        {
            await bot.SendMessage(chatId, ex.Message, cancellationToken: ct);
        }
    }
}
