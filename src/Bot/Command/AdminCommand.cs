using Application.Bottles.Contracts;
using Application.Risk.Contracts;
using Application.Administration;
using Bot.Moderation;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;

//管理员配置，这里面是管理员的配置命令
namespace Bot.Commands;

public sealed class AdminCommand : ITelegramCommand
{
    private readonly IBottleRepository _bottles;
    private readonly IBanRepository _bans;
    private readonly IReportRepository _reports;
    private readonly IUserBlockRepository _blocks;
    private readonly AdminOptions _options;
    private readonly AdminService _admin;

    public AdminCommand(
        IBottleRepository bottles,
        IBanRepository bans,
        IReportRepository reports,
        IUserBlockRepository blocks,
        IOptions<AdminOptions> options,
        AdminService admin)
    {
        _bottles = bottles;
        _bans = bans;
        _reports = reports;
        _blocks = blocks;
        _options = options.Value;
        _admin = admin;
    }

    public bool CanHandle(Message message)
        => message.Text?.Equals("/admin", StringComparison.OrdinalIgnoreCase) == true
        || message.Text?.StartsWith("/admin_", StringComparison.OrdinalIgnoreCase) == true;

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var chatId = message.Chat.Id;
        var fromId = message.From?.Id ?? 0;

        if (!_options.AdminUserIds.Contains(fromId))
        {
            await bot.SendMessage(chatId, "你无权使用管理员命令。", cancellationToken: ct);
            return;
        }

        var text = (message.Text ?? "").Trim();
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        try
        {
            if (parts[0].Equals("/admin", StringComparison.OrdinalIgnoreCase))
            {
                await bot.SendMessage(chatId, "管理员面板", replyMarkup: Bot.Telegram.TelegramButtons.AdminHome(), cancellationToken: ct);
                return;
            }

            switch (parts[0].ToLowerInvariant())
            {
                case "/admin_unban":
                    if (parts.Length < 2 || !long.TryParse(parts[1], out var unbanUserId))
                        throw new InvalidOperationException("用法：/admin_unban <userId>");

                    await _admin.UnbanUserAsync(fromId, unbanUserId, ct);
                    await bot.SendMessage(chatId, $"已解除封禁：{unbanUserId}", cancellationToken: ct);
                    return;

                case "/admin_ban":
                    if (parts.Length < 3 || !long.TryParse(parts[1], out var banUserId) || !int.TryParse(parts[2], out var days))
                        throw new InvalidOperationException("用法：/admin_ban <userId> <days>");

                    var until = DateTimeOffset.UtcNow.AddDays(days);
                    await _admin.BanUserAsync(fromId, banUserId, days, $"管理员封禁 {days} 天", ct);
                    await bot.SendMessage(chatId, $"已封禁：{banUserId}，到期：{until:yyyy-MM-dd HH:mm} UTC", cancellationToken: ct);
                    return;

                case "/admin_bottle_no":
                    if (parts.Length < 2)
                        throw new InvalidOperationException("用法：/admin_bottle_no <bottleNo>");

                    var bno = parts[1];
                    var bottle = await _bottles.GetByNoAsync(bno, ct);
                    if (bottle is null)
                    {
                        await bot.SendMessage(chatId, "未找到该瓶子。", cancellationToken: ct);
                        return;
                    }

                    await bot.SendMessage(
                        chatId,
                        $"BottleNo: {bottle.BottleNo}\nBottleId: {bottle.Id}\nAuthor: {bottle.AuthorUserId}\nCreatedAt: {bottle.CreatedAt:yyyy-MM-dd HH:mm} UTC\nDeleted: {bottle.IsDeleted}\n\n{bottle.Content}",
                        replyMarkup: bottle.IsDeleted ? null : Bot.Telegram.TelegramButtons.AdminReport(bottle.Id, bottle.AuthorUserId),
                        cancellationToken: ct);
                    await _admin.RecordAsync(fromId, "bottle.view", bottle.BottleNo, "管理员查看瓶子", ct);
                    return;

                case "/admin_stats":
                    if (parts.Length < 2 || !long.TryParse(parts[1], out var authorId))
                        throw new InvalidOperationException("用法：/admin_stats <authorUserId>");

                    var reportCnt = await _reports.CountDistinctReportersAsync(authorId, ct);
                    var blockCnt = await _blocks.CountDistinctBlockersAsync(authorId, ct);
                    var bannedUntil = await _bans.GetBannedUntilAsync(authorId, ct);

                    var banText = (bannedUntil is { } u && u > DateTimeOffset.UtcNow)
                        ? $"封禁中，解封：{u:yyyy-MM-dd HH:mm} UTC"
                        : "未封禁";

                    await bot.SendMessage(
                        chatId,
                        $"Author: {authorId}\n被不同用户举报数：{reportCnt}\n被不同用户拉黑数：{blockCnt}\n状态：{banText}",
                        cancellationToken: ct);

                    return;

                case "/admin_search":
                    if (parts.Length < 2) throw new InvalidOperationException("用法：/admin_search <瓶号、用户ID或关键词>");
                    var query = string.Join(' ', parts.Skip(1));
                    var results = await _admin.SearchBottlesAsync(query, 1, 5, ct);
                    if (results.Count == 0)
                    {
                        await bot.SendMessage(chatId, "没有找到瓶子。", cancellationToken: ct);
                        return;
                    }
                    foreach (var item in results)
                    {
                        var content = item.Content.Length > 1200 ? item.Content[..1200] + "…" : item.Content;
                        var actions = item.IsDeleted ? null : Bot.Telegram.TelegramButtons.AdminReport(item.Id, item.AuthorUserId);
                        await bot.SendMessage(chatId, $"瓶号：{item.BottleNo}\n作者：{item.AuthorUserId}\n时间：{item.CreatedAt:yyyy-MM-dd HH:mm} UTC\n删除：{item.IsDeleted}\n\n{content}", replyMarkup: actions, cancellationToken: ct);
                    }
                    await _admin.RecordAsync(fromId, "bottle.search", query, $"结果数：{results.Count}", ct);
                    return;

                case "/admin_user":
                    if (parts.Length < 2 || !long.TryParse(parts[1], out var lookupUserId))
                        throw new InvalidOperationException("用法：/admin_user <userId>");
                    var user = await _admin.GetUserAsync(lookupUserId, ct);
                    var status = user.BannedUntilUtc is { } userBanUntil && userBanUntil > DateTimeOffset.UtcNow ? $"封禁至 {userBanUntil:yyyy-MM-dd HH:mm} UTC" : "未封禁";
                    await bot.SendMessage(chatId, $"用户：{user.UserId}\n活跃瓶子：{user.ActiveBottleCount}\n举报人数：{user.ReportCount}\n拉黑人数：{user.BlockCount}\n状态：{status}", cancellationToken: ct);
                    await _admin.RecordAsync(fromId, "user.view", lookupUserId.ToString(), "查看用户概览", ct);
                    return;

                default:
                    await bot.SendMessage(
                        chatId,
                        "支持命令：\n/admin（打开面板）\n/admin_unban <userId>\n/admin_ban <userId> <days>\n/admin_bottle_no <bottleNo>\n/admin_search <query>\n/admin_user <userId>\n/admin_stats <authorUserId>",
                        cancellationToken: ct);
                    return;
            }
        }
        catch (Exception ex)
        {
            await bot.SendMessage(chatId, ex.Message, cancellationToken: ct);
        }
    }
}
