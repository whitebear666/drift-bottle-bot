namespace Application.Administration;

public sealed record PersonalStats(int Published, int Picked, int ReceivedPickups, int ReceivedLikes, int Favorites);

public interface IEngagementRepository
{
    Task<bool> SetFavoriteAsync(long userId, Guid bottleId, bool saved, CancellationToken ct);
    Task<bool> IsFavoriteAsync(long userId, Guid bottleId, CancellationToken ct);
    Task<IReadOnlyList<Guid>> ListFavoritesAsync(long userId, int skip, int take, CancellationToken ct);
    Task<PersonalStats> GetPersonalStatsAsync(long userId, CancellationToken ct);
}
