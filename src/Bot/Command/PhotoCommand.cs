using Application.Bottles;
using Application.Common;
using Application.Users.Contracts;
using Bot.Telegram;
using Microsoft.Extensions.Logging;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace Bot.Commands;

public sealed class PhotoCommand : ITelegramCommand
{
    private readonly BottleService _bottles;
    private readonly IUserRateLimitRepository _limits;
    private readonly IUserStateRepository _userStates;
    private readonly Application.Administration.IProductAnalyticsRepository? _analytics;
    private readonly Application.Administration.IBottleActivityRepository? _activity;
    private readonly ILogger<PhotoCommand> _logger;
    private readonly SemaphoreSlim _processing = new(1, 1);

    public PhotoCommand(BottleService bottles, IUserRateLimitRepository limits, IUserStateRepository userStates, ILogger<PhotoCommand> logger, Application.Administration.IProductAnalyticsRepository? analytics = null, Application.Administration.IBottleActivityRepository? activity = null)
    {
        _bottles = bottles;
        _limits = limits;
        _userStates = userStates;
        _analytics = analytics;
        _activity = activity;
        _logger = logger;
    }

    public bool CanHandle(Message message) => message.Photo is { Length: > 0 };

    public async Task HandleAsync(ITelegramBotClient bot, Message message, CancellationToken ct)
    {
        var userId = message.From!.Id;
        var chatId = message.Chat.Id;
        try
        {
            var state = await _userStates.GetAsync(userId, ct);
            if (state.IsReplying || state.IsProvidingFeedback)
            {
                var mode = state.IsReplying ? "匿名回复" : "反馈";
                await bot.SendMessage(chatId, $"你正在填写{mode}，这张图片不会作为瓶子发布。请先完成或取消当前操作。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
                return;
            }

            if (!await _limits.TryAcquireAsync(userId, "photo-upload", DateTimeOffset.UtcNow, 5, TimeSpan.FromHours(1), ct))
            {
                await bot.SendMessage(chatId, "图片提交较频繁，请稍后再试。", cancellationToken: ct);
                return;
            }
            await _bottles.ValidatePhotoSubmissionAsync(userId, message.Caption ?? "", ct);
            await _processing.WaitAsync(ct);
            try
            {
                var photo = message.Photo!.OrderByDescending(x => x.FileSize ?? 0).First();
                var file = await bot.GetFile(photo.FileId, ct);
                if (file.FileSize is > ImageFingerprints.MaxImageBytes)
                    throw new InvalidOperationException("图片文件无效或超过 20 MB。请发送常见格式的图片。");
                await using var stream = new BoundedMemoryStream(ImageFingerprints.MaxImageBytes);
                await bot.DownloadFile(file, stream, ct);
                stream.Position = 0;
                var fingerprint = await ImageFingerprints.ComputeAsync(stream, ct);
                var published = await _bottles.PublishPhotoAsync(userId, message.Caption ?? "", photo.FileId, fingerprint.Sha256, fingerprint.PerceptualHashes, ct);
                if (published.status == Application.Bottles.Contracts.PhotoBottleStatus.Published)
                {
                    if (_activity is not null) await _activity.RecordBottleEventAsync(userId, published.bottleId, "publish", DateTimeOffset.UtcNow, ct);
                    else if (_analytics is not null) await _analytics.RecordEventAsync(userId, "publish", published.bottleId, DateTimeOffset.UtcNow, ct);
                }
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
        catch (InvalidOperationException ex)
        {
            await bot.SendMessage(chatId, ex.Message, replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Photo upload failed ({ErrorType})", ex.GetType().Name);
            await bot.SendMessage(chatId, "图片暂时无法处理，请稍后重试。", replyMarkup: BotMenus.MainMenu(), cancellationToken: ct);
        }
    }
}
