namespace Application.Common;

public interface IBotUpdateRecoveryRepository
{
    Task<bool> AuthorizeSkipAsync(long botId, int updateId, string operatorName, CancellationToken ct);
    Task<bool> TryApplySkipAsync(long botId, int updateId, CancellationToken ct);
}
