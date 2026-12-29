using Application.Stories;
using Bot.Telegram;

namespace Test;

public sealed class StoryFormattingTests
{
    [Fact]
    public void Owner_actions_include_story_progress_only_for_story_bottles()
    {
        var id = Guid.NewGuid();
        var normal = TelegramButtons.DeleteMyBottle(id).InlineKeyboard.SelectMany(row => row).ToArray();
        var story = TelegramButtons.DeleteMyBottle(id, true).InlineKeyboard.SelectMany(row => row).ToArray();
        Assert.Single(normal);
        Assert.Equal($"bottle.delete:{id:D}", normal[0].CallbackData);
        Assert.Contains(story, button => button.CallbackData == $"story.read:{id:D}");
        Assert.Contains(story, button => button.CallbackData == $"bottle.delete:{id:D}");
    }

    [Fact]
    public void Story_display_contains_ordered_segments_without_author_ids()
    {
        var now = DateTimeOffset.UtcNow;
        var story = new StorySnapshot(Guid.NewGuid(), 123456789, false, now,
        [
            new StorySegment(1, 123456789, "opening", now),
            new StorySegment(2, 987654321, "continuation", now)
        ]);
        var text = StoryList.FormatStory(story, "story");
        Assert.Equal("story\n\n第 1 段\nopening\n\n第 2 段\ncontinuation", text);
        Assert.DoesNotContain("123456789", text);
        Assert.DoesNotContain("987654321", text);
    }
}
