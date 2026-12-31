using Microsoft.Extensions.Logging.Abstractions;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentReplyProgressRenderingTests
{
    [Fact]
    public async Task Conversation_timestamp_renders_local_minutes_and_exact_accessible_time()
    {
        var at = new DateTime(2026, 11, 5, 16, 0, 1, DateTimeKind.Utc);
        var html = await Render<ConversationTimestamp>(new() { ["At"] = at, ["Label"] = "回复于" });
        Assert.Contains("回复于 00:00</time>", html);
        Assert.Contains("title=\"回复于 2026-11-06 00:00:01\"", html);
        Assert.Contains($"datetime=\"{at:O}\"", html);
    }

    [Fact]
    public void Conversation_time_breaks_on_first_message_five_minutes_or_local_midnight()
    {
        var at = new DateTime(2026, 11, 5, 16, 0, 0, DateTimeKind.Utc);
        Assert.True(ConversationTimeDisplay.StartsGroup(null, at));
        Assert.True(ConversationTimeDisplay.StartsGroup(at.AddSeconds(-1), at));
        Assert.False(ConversationTimeDisplay.StartsGroup(at, at.AddSeconds(299)));
        Assert.True(ConversationTimeDisplay.StartsGroup(at, at.AddMinutes(5)));
    }

    [Fact]
    public void Conversation_dates_show_relative_days_and_identify_older_years()
    {
        using var text = new UiText(null!, null!, new LanguageNotifications(), new Js(), NullLogger<UiText>.Instance);
        var now = new DateTime(2026, 11, 5, 16, 0, 0, DateTimeKind.Utc);
        Assert.Equal("00:00", ConversationTimeDisplay.Relative(now, now, text, false));
        Assert.Equal("昨天 23:59", ConversationTimeDisplay.Relative(now.AddSeconds(-1), now, text, true));
        Assert.Equal("星期三", ConversationTimeDisplay.Relative(now.AddDays(-2), now, text, false));
        Assert.Equal("10-30", ConversationTimeDisplay.Relative(now.AddDays(-7), now, text, false));
        Assert.Equal("2025-11-06", ConversationTimeDisplay.Relative(now.AddYears(-1), now, text, false));
    }
}
