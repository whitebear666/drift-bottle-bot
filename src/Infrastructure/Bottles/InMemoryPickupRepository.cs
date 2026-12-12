using Application.Bottles.Contracts;
using System.Collections.Concurrent;

namespace Infrastructure.Bottles;

public sealed class InMemoryPickupRepository : IPickupRepository
{
    // key: (pickerUserId, bottleId)
    private readonly ConcurrentDictionary<string, DateTimeOffset> _picked = new();
    private readonly ConcurrentDictionary<Guid, int> _pickupCounts = new();
    private readonly ConcurrentDictionary<string, byte> _likes = new();

    private static string Key(long userId, Guid bottleId) => $"{userId}:{bottleId:N}";

    public Task<bool> HasPickedAsync(long pickerUserId, Guid bottleId, CancellationToken ct)
        => Task.FromResult(_picked.ContainsKey(Key(pickerUserId, bottleId)));

    public Task RecordPickupAsync(long pickerUserId, Guid bottleId, DateTimeOffset pickedAtUtc, CancellationToken ct)
    {
        _picked.TryAdd(Key(pickerUserId, bottleId), pickedAtUtc);
        _pickupCounts.AddOrUpdate(bottleId, 1, (_, old) => old + 1);
        return Task.CompletedTask;
    }

    public Task<int> CountPickupsAsync(Guid bottleId, CancellationToken ct)
        => Task.FromResult(_pickupCounts.TryGetValue(bottleId, out var c) ? c : 0);

    public Task<bool> HasLikedAsync(long userId, Guid bottleId, CancellationToken ct)
        => Task.FromResult(_likes.ContainsKey(Key(userId, bottleId)));

    public Task<bool> AddLikeAsync(long userId, Guid bottleId, CancellationToken ct)
        => Task.FromResult(_likes.TryAdd(Key(userId, bottleId), 0));

    public Task<int> CountLikesAsync(Guid bottleId, CancellationToken ct)
        => Task.FromResult(_likes.Keys.Count(key => key.EndsWith($":{bottleId:N}", StringComparison.Ordinal)));
}
