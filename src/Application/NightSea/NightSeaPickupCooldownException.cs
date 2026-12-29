namespace Application.NightSea;

public sealed class NightSeaPickupCooldownException(TimeSpan remaining)
    : InvalidOperationException($"本夜首次参与奖励已到账：+1 次捞取。\n捞瓶子太频繁了，请 {Math.Ceiling(remaining.TotalSeconds)} 秒后再试。")
{
}
