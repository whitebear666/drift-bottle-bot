using Telegram.Bot.Types.ReplyMarkups;

namespace Bot.Telegram;

public static class TelegramButtons
{
    public static InlineKeyboardMarkup AdminQueuePage(string queue, int page, bool hasNext)
    {
        var rows = new List<InlineKeyboardButton[]>();
        var navigation = new List<InlineKeyboardButton>();
        if (page > 1) navigation.Add(InlineKeyboardButton.WithCallbackData("上一页", $"admin.queue:{queue}:{page - 1}"));
        if (hasNext && page < Application.Common.Paging.MaxPage)
            navigation.Add(InlineKeyboardButton.WithCallbackData("下一页", $"admin.queue:{queue}:{page + 1}"));
        if (navigation.Count > 0) rows.Add(navigation.ToArray());
        rows.Add([InlineKeyboardButton.WithCallbackData("返回管理面板", "admin.home")]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup AdminHome()
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("待审举报", "admin.reports"), InlineKeyboardButton.WithCallbackData("管理概览", "admin.dashboard") },
            new[] { InlineKeyboardButton.WithCallbackData("待审消息举报", "admin.message-reports") },
            new[] { InlineKeyboardButton.WithCallbackData("用户反馈", "admin.feedback") },
            new[] { InlineKeyboardButton.WithCallbackData("接龙段落举报", "admin.story-reports") },
            new[] { InlineKeyboardButton.WithCallbackData("盲盒照片人工复核", "admin.blind-photos") },
            new[] { InlineKeyboardButton.WithCallbackData("盲盒风险举报", "admin.blind-reports") },
            new[] { InlineKeyboardButton.WithCallbackData("图片复核队列", "admin.photos") },
            new[] { InlineKeyboardButton.WithCallbackData("搜索瓶子", "admin.search.help"), InlineKeyboardButton.WithCallbackData("审计记录", "admin.audit") }
        });

    public static InlineKeyboardMarkup AdminFeedback(long id)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("标记已处理", $"admin.feedback.resolve:{id}") }
        });

    public static InlineKeyboardMarkup AdminStoryReport(long id, string revision)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("保留此段", $"admin.story.keep:{id}") },
            new[] { InlineKeyboardButton.WithCallbackData("删除整条接龙", $"sd:{id:X}:{revision}") }
        });

    public static InlineKeyboardMarkup AdminReport(Guid bottleId, long authorId, int? revision = null)
    {
        var rows = new List<InlineKeyboardButton[]>
        {
            new[] { InlineKeyboardButton.WithCallbackData("删除瓶子", $"admin.bottle.delete:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("封禁作者 14 天", $"admin.user.ban14:{authorId}") }
        };
        if (revision is { } version)
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("审核通过，保留瓶子", $"ar2:{bottleId:N}:{authorId:X}:{version:X}") });
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("返回管理面板", "admin.home") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup AdminPhoto(Guid bottleId, bool canRelease = true)
    {
        var rows = new List<InlineKeyboardButton[]>();
        if (canRelease) rows.Add([InlineKeyboardButton.WithCallbackData("确认可发布", $"admin.photo.release:{bottleId:D}")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("删除隔离项", $"admin.photo.delete:{bottleId:D}")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("返回管理面板", "admin.home")]);
        return new InlineKeyboardMarkup(rows);
    }

    // callback data formats
    //
    // bottle.delete:{bottleId}
    // bottle.reply:{bottleId}
    // bottle.report:{bottleId}
    // bottle.block:{bottleId}
    //
    // thread.reply:{threadId}
    // message.report:{messageId}            // 举报具体匿名消息
    // thread.block.confirm:{threadId}       // 拉黑二次确认（thread 级）
    // thread.block:{threadId}               // 执行拉黑本会话（thread 级）
    // user.block.permanent.confirm:{threadId}
    //
    // reply.send
    // reply.cancel
    //
    // mybottles.page:{page}
    // mybottles.view:{bottleId}

    public static InlineKeyboardMarkup DeleteMyBottle(Guid bottleId, bool isStoryBottle = false)
    {
        var rows = new List<InlineKeyboardButton[]>();
        if (isStoryBottle)
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("查看接龙进度", $"story.read:{bottleId:D}") });
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("删除我的瓶子", $"bottle.delete:{bottleId:D}") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup PublishDraft(Guid draftId)
        => new(InlineKeyboardButton.WithCallbackData("结束编辑并发布瓶子", $"dp:{draftId:D}"));

    public static InlineKeyboardButton Noop(string text)
        => InlineKeyboardButton.WithCallbackData(text, "noop");

    //这个是捞到瓶子的时候的
    public static InlineKeyboardMarkup PickedBottleActions(Guid bottleId, bool isStoryBottle = false)
    {
        var rows = new List<InlineKeyboardButton[]>
        {
            new[] { InlineKeyboardButton.WithCallbackData("👍 点赞", $"bottle.like:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("收藏", $"fav.save:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报", $"bottle.report:{bottleId:D}") },
        };
        if (isStoryBottle)
        {
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("查看当前接龙", $"story.read:{bottleId:D}") });
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("举报接龙段落", $"story.report:{bottleId:D}") });
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("📖 续写接龙", $"story.continue:{bottleId:D}") });
        }
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("回复", $"bottle.reply:{bottleId:D}") });
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("拉黑", $"bottle.block:{bottleId:D}") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup BottleReportReasons(Guid bottleId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("未成年人相关（紧急）", $"br:{bottleId:D}:minor") },
            new[] { InlineKeyboardButton.WithCallbackData("暴力或威胁（紧急）", $"br:{bottleId:D}:violence") },
            new[] { InlineKeyboardButton.WithCallbackData("骚扰或其他不当内容", $"br:{bottleId:D}:harassment") },
            new[] { InlineKeyboardButton.WithCallbackData("其他", $"br:{bottleId:D}:other") }
        });

    public static InlineKeyboardMarkup StoryContinue(Guid bottleId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("📖 续写这一段接龙", $"story.continue:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报指定段落", $"story.report:{bottleId:D}") }
        });

    public static InlineKeyboardMarkup StoryReportSegments(Guid bottleId, int count)
        => new(Enumerable.Range(1, Math.Clamp(count, 1, 5)).Select(n =>
            new[] { InlineKeyboardButton.WithCallbackData($"举报第 {n} 段", $"sr:{bottleId:D}:{n}") }).ToArray());

    public static InlineKeyboardMarkup StoryReportReasons(Guid bottleId, int sequence)
        => new(new[] { "minor", "violence", "harassment", "other" }.Select(reason =>
            new[] { InlineKeyboardButton.WithCallbackData(reason switch
            {
                "minor" => "未成年人相关", "violence" => "暴力或威胁", "harassment" => "骚扰或不当内容", _ => "其他"
            }, $"srr:{bottleId:D}:{sequence}:{reason}") }).ToArray());

    public static InlineKeyboardMarkup StoryDraftActions(Guid draftId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("提交续写", $"ss:{draftId:D}"), InlineKeyboardButton.WithCallbackData("查看最新故事", $"sp:{draftId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("取消", $"sc:{draftId:D}") }
        });

    public static InlineKeyboardMarkup StoryVersionConfirmation(Guid draftId, int count)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("确认按此版本续写", $"sv:{draftId:D}:{count}") },
            new[] { InlineKeyboardButton.WithCallbackData("返回草稿", $"sp:{draftId:D}") }
        });

    public static InlineKeyboardMarkup StoryCompletedActions(Guid bottleId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("查看完整故事", $"story.view:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报指定段落", $"story.report:{bottleId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报整条接龙", $"bottle.report:{bottleId:D}") }
        });

    public static InlineKeyboardMarkup BlindInvite(string token)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("我已满 18 岁，仅提交本人照片", $"ba3:{token}") }
        });

    public static InlineKeyboardMarkup BlindRetry(string token)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("再次尝试配对", $"ba3:{token}") },
            new[] { InlineKeyboardButton.WithCallbackData("撤回参加同意", $"bw3:{token}") }
        });

    public static InlineKeyboardMarkup BlindCancelWaiting(string token)
        => new(new[] { new[] { InlineKeyboardButton.WithCallbackData("撤回参加同意", $"bw3:{token}") } });

    public static InlineKeyboardMarkup BlindReport(Guid exchangeId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("举报未经同意", $"bxrp:c:{exchangeId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报疑似未成年人", $"bxrp:m:{exchangeId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("举报其他风险", $"bxrp:o:{exchangeId:D}") }
        });

    public static InlineKeyboardMarkup BlindSession(Guid exchangeId, bool canReveal, bool canWithdraw = true, string? portalUrl = null)
    {
        var rows = new List<InlineKeyboardButton[]>();
        if (portalUrl is not null) rows.Add(new[] { InlineKeyboardButton.WithWebApp("查看交换照片", new global::Telegram.Bot.Types.WebAppInfo { Url = portalUrl }) });
        if (canReveal) rows.Add(new[] { InlineKeyboardButton.WithCallbackData("确认揭晓", $"bxrv:{exchangeId:D}") });
        if (canWithdraw) rows.Add(new[] { InlineKeyboardButton.WithCallbackData("退出并删除待审照片", $"bxwd:{exchangeId:D}") });
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("举报风险并停止交换", $"bxrm:{exchangeId:D}") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup AdminBlindPhoto(Guid exchangeId, long userId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("核对批准条件", $"bxpr:{exchangeId:D}:{userId}"), InlineKeyboardButton.WithCallbackData("拒绝并删除", $"bxno:{exchangeId:D}:{userId}") }
        });

    public static InlineKeyboardMarkup ConfirmBlindReview(Guid exchangeId, long userId, string token,
        Application.BlindExchange.BlindReviewChecks checks = Application.BlindExchange.BlindReviewChecks.None)
    {
        var rows = ConfirmBlindReviewStep(token, checks).InlineKeyboard.ToList();
        rows.Add(new[] { InlineKeyboardButton.WithCallbackData("拒绝并删除", $"bxno:{exchangeId:D}:{userId}") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup ConfirmBlindReviewStep(string token, Application.BlindExchange.BlindReviewChecks checks)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var (check, label, code) in new[]
        {
            (Application.BlindExchange.BlindReviewChecks.Ordinary, "普通档", "o"),
            (Application.BlindExchange.BlindReviewChecks.OwnPhoto, "本人照片", "p"),
            (Application.BlindExchange.BlindReviewChecks.Adult, "已成年", "a"),
            (Application.BlindExchange.BlindReviewChecks.VoluntaryConsent, "自愿同意且无风险疑点", "c")
        })
        {
            if ((checks & check) == 0)
            {
                rows.Add(new[] { InlineKeyboardButton.WithCallbackData("确认：" + label, $"bxc:{code}:{token}") });
                break;
            }
        }
        if (checks == Application.BlindExchange.BlindReviewChecks.Required)
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData("批准照片", $"bxok2:{token}") });
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup MyBottlesList(int page, IReadOnlyList<(Guid id, string bottleNo)> items, bool hasNext)
    {
        var rows = new List<InlineKeyboardButton[]>();

        foreach (var it in items)
            rows.Add(new[] { InlineKeyboardButton.WithCallbackData(it.bottleNo, $"mybottles.view:{it.id:D}") });

        var prev = page <= 1
            ? Noop("上一页")
            : InlineKeyboardButton.WithCallbackData("上一页", $"mybottles.page:{page - 1}");

        var next = !hasNext || page >= Application.Common.Paging.MaxPage ? Noop("下一页") : InlineKeyboardButton.WithCallbackData("下一页", $"mybottles.page:{page + 1}");

        rows.Add(new[] { prev, next });

        return new InlineKeyboardMarkup(rows);
    }

    // ===== M3.2：匿名对话 =====
    //这个是回复的时候的
    // 收到匿名回复时的按钮绑定具体消息 ID，以便准确举报。
    public static InlineKeyboardMarkup IncomingAnonymousMessage(Guid threadId, Guid messageId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("继续回复", $"thread.reply:{threadId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("同意交换用户名", $"unlock.ask:{threadId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("查看我的漂流轨迹", $"timeline.open:conversation:{messageId:D}") },
            new[]
            {
                InlineKeyboardButton.WithCallbackData("举报消息", $"message.report:{messageId:D}"),

                // 先走确认流程，拉黑需要二次确认：先进入确认面板，不直接执行
                InlineKeyboardButton.WithCallbackData("拉黑", $"thread.block.confirm:{threadId:D}")
            }
        });

    public static InlineKeyboardMarkup TimelinePage(int page, bool hasNext)
        => new(new[]
        {
            new[]
            {
                page <= 1 ? Noop("上一页") : InlineKeyboardButton.WithCallbackData("上一页", $"timeline.page:{page - 1}"),
                !hasNext || page >= Application.Common.Paging.MaxPage ? Noop("下一页") : InlineKeyboardButton.WithCallbackData("下一页", $"timeline.page:{page + 1}")
            }
        });

    public static InlineKeyboardMarkup ViewTimeline(long notificationId)
        => new(InlineKeyboardButton.WithCallbackData("查看漂流轨迹", $"timeline.open:engagement:{notificationId}"));

    public static InlineKeyboardMarkup NightSeaAgeGate(Guid token)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("我确认已满 18 周岁", $"night.age:{token:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("暂不进入", "noop") }
        });

    // 拉黑确认面板提供会话屏蔽与永久拉黑两种范围。
    public static InlineKeyboardMarkup ConfirmBlock(Guid threadId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("同意，我已想好（拉黑本会话）", $"thread.block:{threadId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("永久拉黑此人", $"ubp:{threadId:D}") },
            new[] { InlineKeyboardButton.WithCallbackData("取消，我再想想", "noop") }
        });

    public static InlineKeyboardMarkup MessageReportReasons(Guid messageId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("骚扰或威胁", $"mr:{messageId:D}:harassment") },
            new[] { InlineKeyboardButton.WithCallbackData("涉及未成年人", $"mr:{messageId:D}:minor"), InlineKeyboardButton.WithCallbackData("暴力", $"mr:{messageId:D}:violence") },
            new[] { InlineKeyboardButton.WithCallbackData("其他", $"mr:{messageId:D}:other") }
        });

    public static InlineKeyboardMarkup AdminMessageReport(long reportId)
        => new(new[]
        {
            new[] { InlineKeyboardButton.WithCallbackData("删除消息", $"admin.message.delete:{reportId}"), InlineKeyboardButton.WithCallbackData("保留消息", $"admin.message.retain:{reportId}") }
        });

    public static InlineKeyboardMarkup ReplySendCancel(Guid draftId)
        => new(new[]
        {
            new[]
            {
                InlineKeyboardButton.WithCallbackData("发送", $"rs:{draftId:D}"),
                InlineKeyboardButton.WithCallbackData("取消", $"rc:{draftId:D}")
            }
        });
}
