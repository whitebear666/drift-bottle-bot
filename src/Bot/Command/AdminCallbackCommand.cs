using Application.Administration;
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

    public AdminCallbackCommand(AdminService admin, IOptions<AdminOptions> options)
    {
        _admin = admin;
        _options = options.Value;
    }

    public bool CanHandle(CallbackQuery query) => query.Data?.StartsWith("admin.", StringComparison.Ordinal) == true;

    public async Task HandleAsync(ITelegramBotClient bot, CallbackQuery query, CancellationToken ct)
    {
        var adminId = query.From.Id;
        if (!_options.AdminUserIds.Contains(adminId))
        {
            await bot.AnswerCallbackQuery(query.Id, "无权操作。", showAlert: true, cancellationToken: ct);
            return;
        }

        var data = query.Data ?? "";
        var chatId = query.Message?.Chat.Id ?? adminId;
        try
        {
            await bot.AnswerCallbackQuery(query.Id, cancellationToken: ct);
            if (data is "admin.home" or "admin.search.help")
            {
                await bot.SendMessage(chatId, data == "admin.home" ? "管理员面板" : "请发送：/admin_search <瓶号、用户ID或内容关键词>", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.dashboard")
            {
                var stats = await _admin.GetDashboardAsync(ct);
                await bot.SendMessage(chatId, $"管理概览\n活跃瓶子：{stats.ActiveBottles}\n待审举报：{stats.PendingReports}\n封禁用户：{stats.ActiveBans}\n有状态记录用户：{stats.UsersWithState}", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
            }
            else if (data == "admin.reports")
            {
                var reports = await _admin.ListReportsAsync(1, 5, ct);
                if (reports.Count == 0)
                    await bot.SendMessage(chatId, "目前没有待审举报。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var report in reports)
                {
                    var content = report.Content.Length > 1200 ? report.Content[..1200] + "…" : report.Content;
                    var priority = report.DistinctReporterCount >= 6 ? "优先审核" : "常规审核";
                    await bot.SendMessage(chatId, $"瓶号：{report.BottleNo}\n作者：{report.AuthorUserId}\n不同举报者：{report.DistinctReporterCount}/6（{priority}）\n最近举报：{report.ReportedAtUtc:yyyy-MM-dd HH:mm} UTC\n\n{content}", replyMarkup: TelegramButtons.AdminReport(report.BottleId, report.AuthorUserId), cancellationToken: ct);
                }
            }
            else if (data == "admin.photos")
            {
                var photos = await _admin.ListPhotoReviewQueueAsync(1, 10, ct);
                if (photos.Count == 0)
                    await bot.SendMessage(chatId, "图片复核队列为空。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
                foreach (var photo in photos)
                {
                    var classification = photo.Status == "Duplicate" ? "机器判定：高置信重复" : "机器判定：相似，需人工确认";
                    await bot.SendPhoto(chatId, global::Telegram.Bot.Types.InputFile.FromFileId(photo.ImageFileId),
                        caption: $"瓶号：{photo.BottleNo}\n作者：{photo.AuthorUserId}\n{classification}\n入队：{photo.CreatedAtUtc:yyyy-MM-dd HH:mm} UTC",
                        replyMarkup: TelegramButtons.AdminPhoto(photo.BottleId), cancellationToken: ct);
                }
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
            else if (data.StartsWith("admin.report.review:", StringComparison.Ordinal))
            {
                var parts = data[20..].Split(':');
                if (parts.Length != 2 || !Guid.TryParse(parts[0], out var reportBottleId) || !long.TryParse(parts[1], out var authorId))
                    throw new InvalidOperationException("举报操作参数无效。");
                await _admin.ReviewReportAsync(adminId, reportBottleId, authorId, ct);
                await bot.SendMessage(chatId, "举报已审核，瓶子保留。", replyMarkup: TelegramButtons.AdminHome(), cancellationToken: ct);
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
        catch (Exception ex)
        {
            await bot.SendMessage(chatId, ex.Message, cancellationToken: ct);
        }
    }
}
