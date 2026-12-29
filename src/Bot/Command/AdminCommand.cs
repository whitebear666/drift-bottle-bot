using Application.Bottles.Contracts;
using Application.Risk.Contracts;
using Application.Administration;
using Application.Common;
using Bot.Moderation;
using Microsoft.Extensions.Options;
using Telegram.Bot;
using Telegram.Bot.Types;
using Domain.Bottles;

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
    private readonly Application.BlindExchange.BlindExchangeService? _blind;
    private readonly IUserRateLimitRepository? _rateLimits;

    public AdminCommand(
        IBottleRepository bottles,
        IBanRepository bans,
        IReportRepository reports,
        IUserBlockRepository blocks,
        IOptions<AdminOptions> options,
        AdminService admin,
        Application.BlindExchange.BlindExchangeService? blind = null,
        IUserRateLimitRepository? rateLimits = null)
    {
        _bottles = bottles;
        _bans = bans;
        _reports = reports;
        _blocks = blocks;
        _options = options.Value;
        _admin = admin;
        _blind = blind;
        _rateLimits = rateLimits;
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
                await bot.SendMessage(chatId, "管理员面板\n产品指标：/admin_metrics", replyMarkup: Bot.Telegram.TelegramButtons.AdminHome(), cancellationToken: ct);
                return;
            }

            switch (parts[0].ToLowerInvariant())
            {
                case "/admin_seed":
                    var seedContent = text.Length > parts[0].Length ? text[parts[0].Length..].Trim() : "";
                    if (seedContent.Length is < 1 or > 480)
                        throw new InvalidOperationException("用法：/admin_seed <话题内容，最多 480 字>");
                    if (_rateLimits is null || !await _rateLimits.TryAcquireAsync(fromId, "admin-seed", DateTimeOffset.UtcNow, 3, TimeSpan.FromMinutes(10), ct))
                        throw new InvalidOperationException("发布较频繁，请稍后再试。");
                    var seedId = Guid.NewGuid();
                    var seed = new Bottle { Id = seedId, BottleNo = "SEED-" + seedId.ToString("N"), AuthorUserId = fromId,
                        Content = "【运营话题】" + seedContent, CreatedAt = DateTimeOffset.UtcNow };
                    await _bottles.AddAsync(seed, ct);
                    await _admin.RecordAsync(fromId, "seed.publish", seedId.ToString("D"), "发布运营话题瓶", ct);
                    await bot.SendMessage(chatId, $"已发布运营话题瓶：{seed.BottleNo}", cancellationToken: ct);
                    return;
                case "/admin_metrics":
                    if (_rateLimits is null || !await _rateLimits.TryAcquireAsync(fromId, "admin-metrics", DateTimeOffset.UtcNow, 6, TimeSpan.FromMinutes(5), ct))
                        throw new InvalidOperationException("指标查询较频繁或服务暂不可用，请稍后再试。");
                    var metrics = await _admin.GetProductAnalyticsAsync(ct);
                    await bot.SendMessage(chatId, MetricPresentation.TelegramSummary(metrics), cancellationToken: ct);
                    return;

                case "/admin_unban":
                    if (parts.Length < 2 || !long.TryParse(parts[1], out var unbanUserId))
                        throw new InvalidOperationException("用法：/admin_unban <userId>");

                    await _admin.UnbanUserAsync(fromId, unbanUserId, ct);
                    await bot.SendMessage(chatId, $"已解除封禁：{unbanUserId}", cancellationToken: ct);
                    return;

                case "/admin_blind_reset":
                    if (parts.Length != 3 || !Guid.TryParse(parts[1], out var resetId) || parts[2] != "CONFIRMED")
                        throw new InvalidOperationException("核查双方实际收取情况后使用：/admin_blind_reset <交换 ID> CONFIRMED");
                    if (_blind is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                    await _blind.ResetClosedExchangeAsync(resetId, fromId, true, ct);
                    await _admin.RecordAsync(fromId, "blind.reset", resetId.ToString("D"), "重置已关闭交换，需重新同意", ct);
                    await bot.SendMessage(chatId, "已释放配对。双方须重新主动确认才能再次参加。", cancellationToken: ct);
                    return;

                case "/admin_blind_revoke":
                    if (parts.Length != 2 || !long.TryParse(parts[1], out var revokedUserId))
                        throw new InvalidOperationException("用法：/admin_blind_revoke <Telegram 用户 ID>");
                    if (_blind is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                    await _blind.RevokeInviteAsync(fromId, revokedUserId, ct);
                    await _admin.RecordAsync(fromId, "blind.invite.revoke", revokedUserId.ToString(), "撤销盲盒邀请", ct);
                    await bot.SendMessage(chatId, "邀请已撤销；未完成交换已关闭。已发送的照片无法撤回。", cancellationToken: ct);
                    return;

                case "/admin_blind_invite":
                    if (parts.Length < 2 || !long.TryParse(parts[1], out var invitedUserId))
                        throw new InvalidOperationException("用法：/admin_blind_invite <Telegram 用户 ID>");
                    if (_blind is null) throw new InvalidOperationException("盲盒交换服务暂不可用。");
                    await _blind.InviteAsync(fromId, invitedUserId, ct);
                    await _admin.RecordAsync(fromId, "blind.invite", invitedUserId.ToString(), "50 人限额盲盒内测邀请", ct);
                    try
                    {
                        await bot.SendMessage(invitedUserId, "你收到盲盒交换内测邀请。请先启动 Bot 查看参与说明。", cancellationToken: ct);
                    }
                    catch
                    {
                        await bot.SendMessage(chatId, "邀请已记录，但 Bot 暂时无法私信该用户；请让对方先打开 Bot 并发送 /start。", cancellationToken: ct);
                        return;
                    }
                    await bot.SendMessage(chatId, $"已邀请用户 {invitedUserId}。当前邀请数：{await _blind.CountInvitesAsync(ct)}/50", cancellationToken: ct);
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
                        "支持命令：\n/admin（打开面板）\n/admin_metrics（产品指标）\n/admin_unban <userId>\n/admin_ban <userId> <days>\n/admin_bottle_no <bottleNo>\n/admin_search <query>\n/admin_user <userId>\n/admin_stats <authorUserId>",
                        cancellationToken: ct);
                    return;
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
