using Application.Bottles;
using Application.Common;
using Application.Users.Contracts;
using Bot.Telegram;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;
using Bot.Moderation;
using Microsoft.Extensions.Options;

namespace Bot.Commands;

public sealed class PhotoCommand : ITelegramCommand
{
    private readonly BottleService _bottles;
    private readonly IUserRateLimitRepository _limits;
    private readonly IUserStateRepository _userStates;
    private readonly Application.Administration.IProductAnalyticsRepository? _analytics;
    private readonly Application.Administration.IBottleActivityRepository? _activity;
    private readonly ILogger<PhotoCommand> _logger;
    private readonly Application.BlindExchange.BlindExchangeService? _blindExchange;
    private readonly AdminOptions _adminOptions;
    private readonly SemaphoreSlim _processing = new(1, 1);

    internal static bool IsExplicitBlindSubmission(string? caption, Guid exchangeId)
        => string.Equals(caption?.Trim(), $"/blind_photo {exchangeId:D}", StringComparison.OrdinalIgnoreCase);

    public PhotoCommand(BottleService bottles, IUserRateLimitRepository limits, IUserStateRepository userStates, ILogger<PhotoCommand> logger, Application.Administration.IProductAnalyticsRepository? analytics = null, Application.Administration.IBottleActivityRepository? activity = null, Application.BlindExchange.BlindExchangeService? blindExchange = null, IOptions<AdminOptions>? adminOptions = null)
    {
        _bottles = bottles;
        _logger = logger;
        _limits = limits;
        _userStates = userStates;
        _analytics = analytics;
        _activity = activity;
        _logger = logger;
        _blindExchange = blindExchange;
        _adminOptions = adminOptions?.Value ?? new AdminOptions();
    }

    public bool CanHandle(Message message) => message.Photo is { Length: > 0 };

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var userId = message.From!.Id;
        var chatId = message.Chat.Id;
        try
        {
            if (await _bottles.HasPhotoMessageAsync(userId, message.MessageId, ct))
            {
                await bot.SendMessage(chatId, "图片已收到，感谢参与。", cancellationToken: ct);
                return;
            }
            var state = await _userStates.GetAsync(userId, ct);
            if (state.IsReplying || state.IsProvidingFeedback || state.IsContinuingStory)
            {
                var mode = state.IsReplying ? "匿名回复" : state.IsProvidingFeedback ? "反馈" : "接龙续写";
                await bot.SendMessage(chatId, $"你正在填写{mode}，这张图片不会作为瓶子发布。请先完成或取消当前操作。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (!await _limits.TryAcquireAsync(userId, "photo-upload", DateTimeOffset.UtcNow, 5, TimeSpan.FromHours(1), ct))
            {
                await bot.SendMessage(chatId, "图片提交较频繁，请稍后再试。", cancellationToken: ct);
                return;
            }
            if (!state.IsComposing && _blindExchange?.Enabled == true)
            {
                var exchange = await _blindExchange.GetCurrentAsync(userId, ct);
                if (exchange is not null)
                {
                    if (!IsExplicitBlindSubmission(message.Caption, exchange.Id))
                    {
                        await bot.SendMessage(chatId, $"这张图片未提交给盲盒审核。如需提交本人照片，请在照片说明中填写 /blind_photo {exchange.Id:D} 后发送。", cancellationToken: ct);
                        return;
                    }
                    if (exchange.OwnPhotoStatus is not null)
                    {
                        await bot.SendMessage(chatId, "本次交换的照片已提交或审核完成，不能重复上传。", cancellationToken: ct);
                        return;
                    }
                    if (exchange.Status is not ("WaitingPhotos" or "Review"))
                    {
                        await bot.SendMessage(chatId, "当前交换不再接收照片。", cancellationToken: ct);
                        return;
                    }
                    await _processing.WaitAsync(ct);
                    try
                    {
                        await _blindExchange.EnsureCanSubmitPhotoAsync(exchange.Id, userId, ct);
                        var photo = message.Photo!.OrderByDescending(x => x.FileSize ?? 0).First();
                        var downloaded = await TelegramPhotoReader.ReadAsync(bot, photo.FileId, ct);
                        await using var original = new MemoryStream(downloaded, writable: false);
                        var sanitized = await ImageFingerprints.SanitizeAsync(original, ct);
                        await _blindExchange.EnsureUniquePhotoAsync(exchange.Id, sanitized.Fingerprint.Sha256, ct);
                        string? safeFileId = null;
                        long reviewChatId = 0;
                        int reviewMessageId = 0;
                        long reviewAttemptId = 0;
                        foreach (var moderatorId in _adminOptions.AdminUserIds.Where(id => id > 0 && id != userId && id != exchange.PartnerUserId).Distinct())
                        {
                            var attempt = await _blindExchange.BeginReviewUploadAsync(exchange.Id, userId, moderatorId, ct);
                            if (attempt is null) throw new InvalidOperationException("存在待核查的审核发送，或交换已失效，请联系管理员。");
                            try
                            {
                                await using var safeStream = new MemoryStream(sanitized.Bytes, writable: false);
                                using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                sendTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                                var reviewMessage = await bot.SendDocument(moderatorId,
                                    global::Telegram.Bot.Types.InputFile.FromStream(safeStream, "blind-exchange-sanitized.jpg"),
                                    caption: $"盲盒照片待人工审核\n交换：{exchange.Id:D}\n提交者：{userId}\n已重新编码并移除原图元数据。", protectContent: true, cancellationToken: sendTimeout.Token);
                                safeFileId = reviewMessage.Document?.FileId;
                                reviewChatId = moderatorId;
                                reviewMessageId = reviewMessage.Id;
                                if (safeFileId is not null)
                                {
                                    await _blindExchange.FinishReviewUploadAsync(attempt.Value, reviewMessageId, ct);
                                    reviewAttemptId = attempt.Value;
                                    break;
                                }
                            }
                            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex) when (ex.ErrorCode == 403)
                            {
                                _logger.LogWarning("Blind review delivery forbidden");
                                if (!await _blindExchange.CancelForbiddenReviewUploadAsync(attempt.Value, ct))
                                    throw new InvalidOperationException("审核发送登记需要管理员核查。");
                                continue;
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                _logger.LogWarning("Blind photo moderator delivery failed (errorType={ErrorType})", ex.GetType().Name);
                                // A timeout may occur after Telegram accepted the photo. Do not forward another copy.
                                throw new InvalidOperationException("审核照片发送结果不确定，请联系管理员核查后再提交。");
                            }
                            throw new InvalidOperationException("审核照片返回信息不完整，请联系管理员核查。");
                        }
                        if (safeFileId is null) throw new InvalidOperationException("所有盲盒审核管理员都暂不可达，照片未提交。请稍后重试。");
                        try
                        {
                            await _blindExchange.SubmitPhotoAsync(exchange.Id, userId, safeFileId, sanitized.Fingerprint.Sha256, ct);
                        }
                        catch
                        {
                            // A withdrawal can race the Telegram upload. Remove the review copy if possible.
                            using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            try
                            {
                                await bot.DeleteMessage(reviewChatId, reviewMessageId, cleanupTimeout.Token);
                                await _blindExchange.CompleteReviewUploadCleanupAsync(reviewAttemptId, reviewMessageId, cleanupTimeout.Token);
                            }
                            catch (Exception ex) { _logger.LogWarning("Blind review copy cleanup failed ({ErrorType})", ex.GetType().Name); }
                            throw;
                        }
                        await bot.SendMessage(chatId, "已收到盲盒照片并安全重编码，正在等待管理员人工审核。对方暂时看不到你的照片。", cancellationToken: ct);
                        return;
                    }
                    finally { _processing.Release(); }
                }
            }
            if (message.Caption?.TrimStart().StartsWith("/blind_photo", StringComparison.OrdinalIgnoreCase) == true)
            {
                await bot.SendMessage(chatId, "盲盒提交未执行：请先结束当前编辑，并确认你有有效的盲盒交换。图片不会作为普通瓶子发布。", cancellationToken: ct);
                return;
            }
            var draftId = await _bottles.ValidatePhotoSubmissionAsync(userId, message.Caption ?? "", ct)
                ?? throw new InvalidOperationException("旧草稿已失效，请取消后重新编辑。");
            await _processing.WaitAsync(ct);
            try
            {
                var photo = message.Photo!.OrderByDescending(x => x.FileSize ?? 0).First();
                var downloaded = await TelegramPhotoReader.ReadAsync(bot, photo.FileId, ct);
                await using var stream = new MemoryStream(downloaded, writable: false);
                var header = new byte[12];
                var headerLength = await stream.ReadAsync(header, ct);
                if (PhotoMediaType.Detect(header.AsSpan(0, headerLength)) is null)
                    throw new InvalidOperationException("请发送 JPEG、PNG、WebP 或 GIF 图片。");
                stream.Position = 0;
                var fingerprint = await ImageFingerprints.ComputeAsync(stream, ct);
                var published = await _bottles.PublishPhotoAsync(userId, message.Caption ?? "", photo.FileId, fingerprint.Sha256, fingerprint.PerceptualHashes, ct, draftId.DraftId, message.MessageId, draftId.Text);
                await bot.SendMessage(chatId, "图片已收到，感谢参与。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
            }
            finally
            {
                _processing.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (Bot.Telegram.TransientFailure.Is(ex)) { throw; }
        catch (InvalidOperationException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }

}
