namespace Application.Administration;

public interface IRegionalPoolRepository
{
    Task<string?> GetRegionAsync(long userId, CancellationToken ct);
    Task SetRegionAsync(long userId, string? region, CancellationToken ct);
}

public static class RegionalPool
{
    public static readonly string[] Regions = ["华北", "东北", "华东", "华中", "华南", "西南", "西北"];
    public static bool IsValid(string? region) => region is null || Regions.Contains(region, StringComparer.Ordinal);
}
