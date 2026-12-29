using Application.Bottles.Contracts;
using Application.Common;
using Application.Risk.Contracts;
using Application.Users.Contracts;
using Domain.Bottles;
using System.Security.Cryptography;


namespace Application.Bottles;

public sealed class BottleService
{
    private const int MaxBottleLength = 500;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private readonly TimeSpan _expireAfter;
    private readonly int _maxPickupCount;

    private readonly IClock _clock;
    private readonly IBottleRepository _bottles;
    private readonly IPickupRepository _pickups;
    private readonly IUserStateRepository _users;
    private readonly IUserBlockRepository _blocks;
    private readonly IBanRepository _bans;
    private readonly Application.NightSea.NightSeaService? _nightSea;


    public BottleService(IClock clock, IBottleRepository bottles, IPickupRepository pickups, IUserStateRepository users, IUserBlockRepository blocks, IBanRepository bans, BottleOptions? options = null, Application.NightSea.NightSeaService? nightSea = null)
    {
        _clock = clock;
        _bottles = bottles;
        _pickups = pickups;
        _users = users;
        _blocks = blocks;
        _bans = bans;
        _nightSea = nightSea;
        var settings = options ?? new BottleOptions();
        if (settings.ExpireDays < 1 || settings.MaxPickupCount < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "瓶子有效期和捞取上限必须大于 0。");
        _expireAfter = TimeSpan.FromDays(settings.ExpireDays);
        _maxPickupCount = settings.MaxPickupCount;

    }

    public async Task<bool> StartComposeAsync(long userId, CancellationToken ct, bool nightSea = false, bool story = false)
    {
        if (nightSea && story) throw new InvalidOperationException("接龙瓶暂不支持发布到深夜海域。");
        await EnsureNotBannedAsync(userId, ct);
        var s = await _users.GetAsync(userId, ct);
        if (s.IsComposing || s.IsContinuingStory || s.IsReplying || s.IsProvidingFeedback)
            throw new InvalidOperationException("请先完成或取消当前操作。");
        if (nightSea)
        {
            if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
            var result = await _nightSea.StartComposeAsync(userId, Guid.NewGuid(), ct);
            if (!result.Started) throw new InvalidOperationException("请先完成或取消当前操作。");
            return result.RewardGranted;
        }
        s.IsComposing = true;
        s.ComposeDraftId = Guid.NewGuid();
        s.Draft = "";
        s.IsNightSeaDraft = nightSea;
        s.IsStoryDraft = story;
        if (!await _users.TryStartEditingAsync(s, ct))
            throw new InvalidOperationException("请先完成或取消当前操作。");
        return false;
    }

    public async Task AppendDraftAsync(long userId, string line, CancellationToken ct, int? messageId = null)
    {
        var s = await _users.GetAsync(userId, ct);
        if (!s.IsComposing)
            throw new InvalidOperationException("你还没有开始编辑瓶子。请先点击“开始发一个瓶子”。");
        if (s.ComposeDraftId is null) throw new InvalidOperationException("旧草稿已失效，请重新开始。");
        await _users.AppendComposeDraftAsync(userId, s.ComposeDraftId.Value, line, MaxBottleLength, messageId, ct);
    }
    //发布瓶子
    public async Task<(Guid bottleId, string bottleNo, int pickupQuota)> PublishAsync(long userId, CancellationToken ct, Guid? expectedDraftId = null)
    {
        //先做封禁拦截
        await EnsureNotBannedAsync(userId, ct);
        //当前时间
        var now = _clock.UtcNow;

        var s = await _users.GetAsync(userId, ct);
        if (expectedDraftId is { } retryId && retryId != Guid.Empty && _bottles is IAtomicPublishRepository receipts)
        {
            var published = await receipts.FindPublishedDraftAsync(userId, retryId, ct);
            if (published is not null) return (published.Id, published.BottleNo, s.PickupQuota);
        }
        //发布前封禁检查
        var bannedUntil = await _bans.GetBannedUntilAsync(userId, ct);
        if (bannedUntil is { } u && u > now)
            throw new InvalidOperationException(Application.Common.BeijingTime.BanMessage(u));
        if (!s.IsComposing)
            throw new InvalidOperationException("你还没有开始编辑瓶子。请先点击“开始发一个瓶子”。");
        if (expectedDraftId is { } expected && (expected == Guid.Empty || s.ComposeDraftId != expected))
            throw new InvalidOperationException("此按钮属于之前的草稿，请使用当前草稿的按钮。");

        /*if (s.LastPublishAtUtc is { } last && now - last < Cooldown)
            throw new InvalidOperationException("发布太频繁了，请 1 分钟后再试。");*/
        if (s.LastPublishAtUtc is { } last)
        {
            var remain = Cooldown - (now - last);
            if (remain > TimeSpan.Zero)
                throw new InvalidOperationException($"发布太频繁了，请 {Math.Ceiling(remain.TotalSeconds)} 秒后再试。");
        }

        var content = (s.Draft ?? "").Trim();
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidOperationException("不允许发布空瓶子。");

        if (content.Length > MaxBottleLength)
            throw new InvalidOperationException($"瓶子内容最多 {MaxBottleLength} 字。");

        var bottleNo = await GenerateBottleNoAsync(now, ct);

        var bottle = new Bottle
        {
            Id = Guid.NewGuid(),
            BottleNo = bottleNo,
            AuthorUserId = userId,
            Content = content,
            CreatedAt = now,
            IsNightSea = s.IsNightSeaDraft,
            IsStoryBottle = s.IsStoryDraft,
            IsDeleted = false
        };

        if (_bottles is IAtomicPublishRepository atomicPublisher)
        {
            var quota = await atomicPublisher.PublishBottleAsync(bottle, now, Cooldown, ct, expectedDraftId);
            if (expectedDraftId is { } draftId && await atomicPublisher.FindPublishedDraftAsync(userId, draftId, ct) is { } actual)
                return (actual.Id, actual.BottleNo, quota);
            return (bottle.Id, bottle.BottleNo, quota);
        }

        await _bottles.AddAsync(bottle, ct);

        // quota +1
        s.PickupQuota += 1;

        // exit compose
        s.IsComposing = false;
        s.Draft = "";
        s.IsNightSeaDraft = false;
        s.IsStoryDraft = false;
        s.LastPublishAtUtc = now;

        await _users.SaveAsync(s, ct);

        return (bottle.Id, bottle.BottleNo, s.PickupQuota);
    }

    public async Task<PhotoDraftSnapshot?> ValidatePhotoSubmissionAsync(long userId, string caption, CancellationToken ct)
    {
        await EnsureNotBannedAsync(userId, ct);
        var state = await _users.GetAsync(userId, ct);
        if (state.IsStoryDraft) throw new InvalidOperationException("接龙瓶暂不支持图片，请发送文字故事开头。");
        var now = _clock.UtcNow;
        if (!state.IsComposing || state.IsReplying || state.IsProvidingFeedback)
            throw new InvalidOperationException("请先从私聊菜单开始编辑瓶子，再发送图片。");
        if (state.LastPublishAtUtc is { } last && now - last < Cooldown)
            throw new InvalidOperationException($"发布太频繁了，请 {Math.Ceiling((Cooldown - (now - last)).TotalSeconds)} 秒后再试。");
        var content = string.Join("\n", new[] { state.Draft?.Trim(), caption.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (content.Length > MaxBottleLength)
            throw new InvalidOperationException($"图片说明最多 {MaxBottleLength} 字。");
        return state.ComposeDraftId is { } id ? new PhotoDraftSnapshot(id, state.Draft ?? "") : null;
    }

    public async Task<(Guid bottleId, string bottleNo, PhotoBottleStatus status, int pickupQuota)> PublishPhotoAsync(
        long userId, string caption, string imageFileId, string sha256, IReadOnlyList<string> fingerprints, CancellationToken ct, Guid? expectedDraftId = null, int? messageId = null, string? expectedDraftText = null)
    {
        await EnsureNotBannedAsync(userId, ct);
        if (_bottles is not IPhotoBottleRepository photoRepository)
            throw new InvalidOperationException("图片瓶子存储尚未配置。");
        var now = _clock.UtcNow;
        var state = await _users.GetAsync(userId, ct);
        if (expectedDraftId is { } expected && state.ComposeDraftId != expected)
            throw new InvalidOperationException("图片草稿已变化，请重新提交。");
        if (expectedDraftText is not null && (state.Draft ?? "") != expectedDraftText)
            throw new InvalidOperationException("图片草稿内容已变化，请重新提交。");
        if (state.IsStoryDraft) throw new InvalidOperationException("接龙瓶暂不支持图片，请发送文字故事开头。");
        if (!state.IsComposing || state.IsReplying || state.IsProvidingFeedback)
            throw new InvalidOperationException("请先从私聊菜单开始编辑瓶子，再发送图片。");
        if (state.LastPublishAtUtc is { } last && now - last < Cooldown)
            throw new InvalidOperationException($"发布太频繁了，请 {Math.Ceiling((Cooldown - (now - last)).TotalSeconds)} 秒后再试。");
        var content = string.Join("\n", new[] { state.Draft?.Trim(), caption.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (content.Length > MaxBottleLength)
            throw new InvalidOperationException($"图片说明最多 {MaxBottleLength} 字。");
        var bottle = new Bottle
        {
            Id = Guid.NewGuid(), BottleNo = await GenerateBottleNoAsync(now, ct), AuthorUserId = userId,
            Content = content, CreatedAt = now, IsNightSea = state.IsNightSeaDraft, IsStoryBottle = state.IsStoryDraft
        };
        var result = await photoRepository.AddPhotoBottleAsync(bottle, imageFileId, sha256, fingerprints, ct, expectedDraftId ?? state.ComposeDraftId, messageId, expectedDraftText ?? state.Draft ?? "");
        return (result.BottleId ?? bottle.Id, result.BottleNo ?? bottle.BottleNo, result.Status, result.PickupQuota);
    }

    public Task<bool> HasPhotoMessageAsync(long userId, int messageId, CancellationToken ct)
        => _bottles is IPhotoBottleRepository photos ? photos.HasPhotoMessageAsync(userId, messageId, ct) : Task.FromResult(false);
   
    public async Task<bool> DeleteMyBottleAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        return await _bottles.DeleteByIdAsync(bottleId, userId, now, ct);
    }
    //捞取瓶子
    public async Task<(Guid bottleId, string bottleNo, string content, int pickupCount, int pickupQuota, int likeCount, string? ImageFileId, long AuthorUserId, bool IsStoryBottle, bool RewardGranted)> PickupAsync(long userId, CancellationToken ct, bool nightSea = false, int? messageId = null)
    {
        //捞前封禁拦截
        await EnsureNotBannedAsync(userId, ct);
        var now = _clock.UtcNow;
        if (nightSea)
        {
            if (_nightSea is null) throw new InvalidOperationException("深夜海域暂不可用。");
            if (!Application.NightSea.NightSeaPolicy.IsOpen(now))
                throw new InvalidOperationException("深夜海域仅在北京时间 23:00 至次日 03:00 开放捞取。夜海瓶子会在开海时苏醒。");
            if (!await _nightSea.HasAdultConsentAsync(userId, ct))
                throw new InvalidOperationException("请先确认已满 18 周岁，才能进入深夜海域。");
            if (_bottles is not IAtomicPickupRepository)
                await _nightSea.BeginNightPickupAsync(userId, ct);
        }

        if (_bottles is IAtomicPickupRepository atomicPickups)
        {
            var outcome = await atomicPickups.TryPickupAsync(userId, now, now - _expireAfter, _maxPickupCount, nightSea, ct, messageId);
            return outcome.Failure switch
            {
                AtomicPickupFailure.Banned => throw new InvalidOperationException("封禁期间不能捞取瓶子。"),
                AtomicPickupFailure.NightAccessDenied => throw new InvalidOperationException("当前不在夜海开放时段，或尚未确认成年。"),
                AtomicPickupFailure.NoQuota => throw new InvalidOperationException("你当前没有捞取次数。先发布一个瓶子，才能捞一个瓶子。"),
                AtomicPickupFailure.Cooldown when outcome.RewardGranted => throw new Application.NightSea.NightSeaPickupCooldownException(outcome.CooldownRemaining),
                AtomicPickupFailure.Cooldown => throw new InvalidOperationException($"捞瓶子太频繁了，请 {Math.Ceiling(outcome.CooldownRemaining.TotalSeconds)} 秒后再试。"),
                AtomicPickupFailure.ReplayUnavailable => throw new InvalidOperationException("此前捞到的瓶子已不可查看。"),
                AtomicPickupFailure.NoEligibleBottle when nightSea => throw new Application.NightSea.NightSeaPoolEmptyException(outcome.RewardGranted),
                AtomicPickupFailure.NoEligibleBottle => throw new InvalidOperationException("海里暂时没有可捞的瓶子。来扔一个瓶子，或晚点再来看看吧。"),
                _ => (outcome.Bottle!.Id, outcome.Bottle.BottleNo, outcome.Bottle.Content, outcome.PickupCount, outcome.PickupQuota, outcome.LikeCount, outcome.Bottle.ImageFileId, outcome.Bottle.AuthorUserId, outcome.Bottle.IsStoryBottle, outcome.RewardGranted)
            };
        }

        var s = await _users.GetAsync(userId, ct);
        //捞前封禁检查
        var bannedUntil = await _bans.GetBannedUntilAsync(userId, ct);
        if (bannedUntil is { } u && u > now)
            throw new InvalidOperationException(Application.Common.BeijingTime.BanMessage(u));
        /*if (s.LastPickupAtUtc is { } last && now - last < Cooldown)
            throw new InvalidOperationException("捞瓶子太频繁了，请 1 分钟后再试。");*/
        if (s.LastPickupAtUtc is { } last)
        {
            var remain = Cooldown - (now - last);
            if (remain > TimeSpan.Zero)
                throw new InvalidOperationException($"捞瓶子太频繁了，请 {Math.Ceiling(remain.TotalSeconds)} 秒后再试。");
        }

        if (s.PickupQuota <= 0)
            throw new InvalidOperationException("你当前没有捞取次数。先发布一个瓶子，才能捞一个瓶子。");

        var expireBefore = now - _expireAfter;

        // 访问时清理：把过期瓶子标记为 deleted（满足“90 天自动删除”）
        await _bottles.DeleteExpiredAsync(expireBeforeUtc: expireBefore, deletedAtUtc: now, ct);

        var candidates = await _bottles.ListEligibleForPickupAsync(now, expireBefore, nightSea, ct);

        // filter: not self, not already picked
        var eligible = new List<Bottle>();
        foreach (var b in candidates)
        {
            if (b.AuthorUserId == userId) continue;
            if (await _pickups.HasPickedAsync(userId, b.Id, ct)) continue;
            if (await _blocks.IsBlockedAsync(userId, b.AuthorUserId, ct)) continue;//候选过滤里加拉黑过滤
            var authorBannedUntil = await _bans.GetBannedUntilAsync(b.AuthorUserId, ct);
            if (authorBannedUntil is { } authorBanExpiry && authorBanExpiry > now) continue;
            if (await _pickups.CountPickupsAsync(b.Id, ct) >= _maxPickupCount) continue;
            eligible.Add(b);

        }

        if (eligible.Count == 0)
        {
            if (nightSea) throw new Application.NightSea.NightSeaPoolEmptyException();
            throw new InvalidOperationException("海里暂时没有可捞的瓶子。来扔一个瓶子，或晚点再来看看吧。");
        }

        // random pick
        var picked = eligible[RandomNumberGenerator.GetInt32(eligible.Count)];

        await _pickups.RecordPickupAsync(userId, picked.Id, now, ct);

        // consume quota only on success
        s.PickupQuota -= 1;
        s.LastPickupAtUtc = now;
        await _users.SaveAsync(s, ct);

        var count = await _pickups.CountPickupsAsync(picked.Id, ct);

        var likeCount = await _pickups.CountLikesAsync(picked.Id, ct);
        return (picked.Id, picked.BottleNo, picked.Content, count, s.PickupQuota, likeCount, picked.ImageFileId, picked.AuthorUserId, picked.IsStoryBottle, false);
    }

    public async Task<Domain.Bottles.Bottle?> GetFavoriteForViewingAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        return bottle is not null && await CanDeliverPickupAsync(userId, bottleId, bottle.IsNightSea, ct) ? bottle : null;
    }

    public Task<bool> CanDeliverPickupAsync(long userId, Guid bottleId, bool nightSea, CancellationToken ct)
    {
        if (userId <= 0 || bottleId == Guid.Empty) return Task.FromResult(false);
        var now = _clock.UtcNow;
        return _bottles is IAtomicPickupRepository atomic
            ? atomic.CanDeliverPickupAsync(userId, bottleId, nightSea, now, now - _expireAfter, ct)
            : Task.FromResult(false);
    }

    public async Task<int> LikeBottleAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await EnsureNotBannedAsync(userId, ct);
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || bottle.IsDeleted)
            throw new InvalidOperationException("瓶子不存在或已删除。");
        if (await _blocks.IsBlockedAsync(userId, bottle.AuthorUserId, ct) ||
            await _blocks.IsBlockedAsync(bottle.AuthorUserId, userId, ct))
            throw new InvalidOperationException("你无法与该瓶子互动。");
        if (await _bans.GetBannedUntilAsync(bottle.AuthorUserId, ct) is { } until && until > _clock.UtcNow)
            throw new InvalidOperationException("该瓶子暂不可用。");
        if (!await _pickups.HasPickedAsync(userId, bottleId, ct))
            throw new InvalidOperationException("只有捞到过这个瓶子的用户才能点赞。");
        if (!await _pickups.AddLikeAsync(userId, bottleId, ct))
            throw new InvalidOperationException("你已经给这个瓶子点过赞了。");
        return await _pickups.CountLikesAsync(bottleId, ct);
    }

    public async Task<long> GetBottleAuthorUserIdAsync(Guid bottleId, CancellationToken ct)
    {
        var bottle = await _bottles.GetByIdAsync(bottleId, ct);
        if (bottle is null || bottle.IsDeleted) throw new InvalidOperationException("瓶子不存在或已删除。");
        return bottle.AuthorUserId;
    }

    public async Task<IReadOnlyList<(Guid id, string bottleNo)>> ListMyBottlesAsync(long userId, int page, int pageSize, CancellationToken ct, int? offsetPageSize = null)
    {
        await EnsureNotBannedAsync(userId, ct);
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 5;

        pageSize = Math.Min(pageSize, 100);
        var skip = Paging.Offset(page, offsetPageSize ?? pageSize);
        var includeNightSea = _nightSea is not null && await _nightSea.HasAdultConsentAsync(userId, ct);
        var items = await _bottles.ListByAuthorAsync(userId, skip, pageSize, ct, includeNightSea);
        return items.Select(b => (b.Id, b.BottleNo)).ToList();
    }

    private async Task<string> GenerateBottleNoAsync(DateTimeOffset nowUtc, CancellationToken ct)
    {
        var datePart = nowUtc.ToString("yyyyMMdd");

        // retry a few times if collision
        for (var i = 0; i < 10; i++)
        {
            var suffix = RandomSuffix(8);
            var no = $"{datePart}-{suffix}";

            if (!await _bottles.BottleNoExistsAsync(no, ct))
                return no;
        }

        throw new InvalidOperationException("生成瓶子编号失败，请重试。");
    }

    private static string RandomSuffix(int length)
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        Span<char> buf = stackalloc char[length];

        for (var i = 0; i < length; i++)
            buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];

        return new string(buf);

    }
    public async Task<(string bottleNo, string content, int pickupCount, bool isStoryBottle)> GetMyBottleDetailAsync(long userId, Guid bottleId, CancellationToken ct)
    {
        await EnsureNotBannedAsync(userId, ct);
        var b = await _bottles.GetByIdAsync(bottleId, ct);
        if (b is null || b.IsDeleted)
            throw new InvalidOperationException("瓶子不存在或已删除。");

        if (b.AuthorUserId != userId)
            throw new InvalidOperationException("你无权查看这个瓶子。");

        if (b.IsNightSea && (_nightSea is null || !await _nightSea.HasAdultConsentAsync(userId, ct)))
            throw new InvalidOperationException("请先确认已满 18 周岁，才能查看深夜瓶。");

        var count = await _pickups.CountPickupsAsync(bottleId, ct);
        return (b.BottleNo, b.Content, count, b.IsStoryBottle);
    }

    //封禁检查
    private async Task EnsureNotBannedAsync(long userId, CancellationToken ct)
    {
        var now = _clock.UtcNow;
        var until = await _bans.GetBannedUntilAsync(userId, ct);
        if (until is { } u && u > now)
            throw new InvalidOperationException(Application.Common.BeijingTime.BanMessage(u));
    }
}
