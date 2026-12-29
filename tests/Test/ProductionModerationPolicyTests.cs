using Application.Common;

namespace Test;

public sealed class ProductionModerationPolicyTests
{
    [Fact]
    public void Production_requires_valid_moderator_ids()
    {
        Assert.Throws<InvalidOperationException>(() => ProductionModerationPolicy.Validate([]));
        Assert.Throws<InvalidOperationException>(() => ProductionModerationPolicy.Validate([123, 0]));
        Assert.Throws<InvalidOperationException>(() => ProductionModerationPolicy.Validate([-1]));
        ProductionModerationPolicy.Validate([123, 456]);
    }
}
