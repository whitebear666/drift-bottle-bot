namespace Application.Common;

public interface ITelegramDeliveryCooldown
{
    Task<DateTimeOffset?> GetTelegramDeliveryCooldownAsync(CancellationToken ct);
    Task ExtendTelegramDeliveryCooldownAsync(DateTimeOffset untilUtc, CancellationToken ct);
}
