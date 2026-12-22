namespace Application.Common;

public interface IDatabaseHealthRepository
{
    Task<bool> IsDatabaseReadyAsync(CancellationToken ct);
}
