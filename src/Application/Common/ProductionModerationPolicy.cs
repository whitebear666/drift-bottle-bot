namespace Application.Common;

public static class ProductionModerationPolicy
{
    public static void Validate(IEnumerable<long> moderatorIds)
    {
        var ids = moderatorIds.ToArray();
        if (ids.Length == 0 || ids.Any(id => id <= 0))
            throw new InvalidOperationException("Production requires at least one valid Moderation:AdminUserIds entry for risk alerts.");
    }
}
