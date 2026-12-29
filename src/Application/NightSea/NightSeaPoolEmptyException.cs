namespace Application.NightSea;

public sealed class NightSeaPoolEmptyException(bool rewardGranted = false)
    : InvalidOperationException((rewardGranted ? "本夜首次参与奖励已到账：+1 次捞取。\n" : "") +
        "夜海池暂时没有可捞的瓶子，瓶子会在下一次开海时继续等待。")
{
}
