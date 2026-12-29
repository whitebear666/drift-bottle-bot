using Telegram.Bot.Types.ReplyMarkups;

namespace Bot.Telegram;

public static class BotMenus
{
    public const string StartCompose = "开始发一个瓶子";
    public const string StartStoryCompose = "发布接龙瓶";
    public const string Publish = "结束编辑并发布瓶子";
    public const string Pickup = "捞一个瓶子";
    public const string MyBottles = "查看我发过的瓶子";
    public const string MyStories = "我的完结接龙";
    public const string MyTimeline = "我的漂流轨迹";
    public const string Feedback = "反馈/建议";
    public const string NightSea = "🌙 深夜海域";
    public const string NightSeaCompose = "夜海发瓶";
    public const string NightSeaPickup = "夜海捞瓶";
    public const string NightSeaReminder = "开海提醒订阅/取消";
    public const string NightSeaSubscribe = "订阅开海提醒";
    public const string NightSeaUnsubscribe = "取消开海提醒";
    public const string NightSeaRevoke = "撤回成年声明";
    public const string NightSeaReturn = "返回主菜单";

    public static bool IsMenuText(string? text) => text is StartCompose or StartStoryCompose or Publish or Pickup
        or MyBottles or MyStories or MyTimeline or Feedback or NightSea or NightSeaCompose or NightSeaPickup
        or NightSeaReminder or NightSeaSubscribe or NightSeaUnsubscribe or NightSeaRevoke or NightSeaReturn;

    public static ReplyKeyboardMarkup MainMenu()
        => new(new[]
        {
            new KeyboardButton[] { StartCompose, StartStoryCompose, Publish },
            new KeyboardButton[] { Pickup, MyBottles, MyStories },
            new KeyboardButton[] { MyTimeline, NightSea, Feedback }
        })
        {
            ResizeKeyboard = true
        };

    public static ReplyKeyboardMarkup NightSeaMenu()
        => new(new[]
        {
            new KeyboardButton[] { NightSeaCompose, NightSeaPickup },
            new KeyboardButton[] { NightSeaSubscribe, NightSeaUnsubscribe },
            new KeyboardButton[] { NightSeaRevoke, NightSeaReturn }
        }) { ResizeKeyboard = true };
}
