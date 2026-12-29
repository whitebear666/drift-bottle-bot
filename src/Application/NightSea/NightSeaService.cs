using Application.Common;

namespace Application.NightSea;

public sealed class NightSeaService(INightSeaRepository repository, IClock clock)
{
    public Task<NightComposeStart> StartComposeAsync(long userId, Guid draftId, CancellationToken ct)
    {
        if (userId <= 0 || draftId == Guid.Empty) throw new InvalidOperationException("用户或草稿状态无效。");
        return repository.TryStartNightComposeAsync(userId, draftId, clock.UtcNow, ct);
    }

    public Task<bool> HasAdultConsentAsync(long userId, CancellationToken ct) => repository.HasAdultConsentAsync(userId, clock.UtcNow, ct);

    public Task<bool> CanDeliverReminderAsync(long userId, DateTimeOffset cycleStartUtc, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (!NightSeaPolicy.IsOpen(now) || NightSeaPolicy.CycleStartUtc(NightSeaPolicy.CycleDate(now)) != cycleStartUtc)
            return Task.FromResult(false);
        return repository.IsReminderActiveAsync(userId, now, ct);
    }

    public Task<bool> CanSendClaimedReminderAsync(long notificationId, long userId, DateTimeOffset cycleStartUtc, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (!NightSeaPolicy.IsOpen(now) || NightSeaPolicy.CycleStartUtc(NightSeaPolicy.CycleDate(now)) != cycleStartUtc)
            return Task.FromResult(false);
        return repository.CanSendClaimedReminderAsync(notificationId, userId, cycleStartUtc, now, ct);
    }

    public Task RevokeAdultAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        return repository.RevokeAdultAsync(userId, clock.UtcNow, ct);
    }

    public Task<Guid> CreateAgeChallengeAsync(long userId, CancellationToken ct)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        return repository.CreateAgeChallengeAsync(userId, clock.UtcNow, ct);
    }

    public Task<bool> ConfirmAgeChallengeAsync(long userId, Guid token, CancellationToken ct)
        => userId <= 0 || token == Guid.Empty ? Task.FromResult(false) : repository.ConfirmAgeChallengeAsync(userId, token, clock.UtcNow, ct);

    public async Task<bool> BeginParticipationAsync(long userId, CancellationToken ct)
    {
        if (!await HasAdultConsentAsync(userId, ct))
            throw new InvalidOperationException("请先确认已满 18 周岁，才能进入深夜海域。");
        var now = clock.UtcNow;
        if (!NightSeaPolicy.IsOpen(now)) return false;
        return await repository.TryGrantParticipationRewardAsync(userId, NightSeaPolicy.CycleDate(now), now, ct);
    }

    public async Task<bool> BeginNightPickupAsync(long userId, CancellationToken ct)
    {
        if (!NightSeaPolicy.IsOpen(clock.UtcNow))
            throw new InvalidOperationException("深夜海域仅在北京时间 23:00 至次日 03:00 开放捞取。夜海瓶子会在开海时苏醒。");
        return await BeginParticipationAsync(userId, ct);
    }

    public async Task<bool> ToggleReminderSubscriptionAsync(long userId, CancellationToken ct)
    {
        if (!await HasAdultConsentAsync(userId, ct))
            throw new InvalidOperationException("请先确认已满 18 周岁，才能订阅深夜海域提醒。");
        return await repository.ToggleReminderSubscriptionAsync(userId, clock.UtcNow, ct);
    }

    public async Task<bool> SetReminderSubscriptionAsync(long userId, bool enabled, CancellationToken ct, int? messageId = null)
    {
        if (userId <= 0) throw new InvalidOperationException("用户状态无效。");
        if (enabled && !await HasAdultConsentAsync(userId, ct))
            throw new InvalidOperationException("请先确认已满 18 周岁，才能管理深夜海域提醒。");
        return await repository.SetReminderSubscriptionAsync(userId, enabled, clock.UtcNow, ct, messageId);
    }

    public async Task<bool> TryEnqueueOpenRemindersAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (!NightSeaPolicy.IsOpen(now)) return false;
        var cycle = NightSeaPolicy.CycleDate(now);
        await repository.EnqueueOpenRemindersAsync(cycle, now, ct);
        return true;
    }
}
