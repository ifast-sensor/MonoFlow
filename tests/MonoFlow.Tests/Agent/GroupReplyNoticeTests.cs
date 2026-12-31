using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class GroupReplyNoticeTests
{
    [Fact]
    public void Receive_starts_discussion_or_mention_receipt()
    {
        var notices = new GroupReplyNotices();
        var conversation = Guid.NewGuid();

        Assert.True(notices.Receive(conversation, mentioned: false));
        var plain = notices.Get(conversation)!;
        Assert.Equal(GroupReplyPhase.Received, plain.Phase);
        Assert.False(plain.Mentioned);
        Assert.Null(plain.TurnId);

        Assert.True(notices.Receive(conversation, mentioned: true));
        Assert.True(notices.Get(conversation)!.Mentioned);
    }

    [Fact]
    public void Queue_only_applies_before_the_reply_turn_starts()
    {
        var notices = new GroupReplyNotices();
        var conversation = Guid.NewGuid();

        Assert.False(notices.Queue(conversation));
        notices.Receive(conversation, mentioned: false);
        Assert.True(notices.Queue(conversation));
        Assert.Equal(GroupReplyPhase.Queued, notices.Get(conversation)!.Phase);
        Assert.False(notices.Queue(conversation));
    }

    [Fact]
    public void Start_binds_the_turn_and_clear_only_matches_its_batch()
    {
        var notices = new GroupReplyNotices();
        var conversation = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        notices.Receive(conversation, mentioned: false);
        Assert.True(notices.Start(conversation, first));
        Assert.Equal(first, notices.Get(conversation)!.TurnId);

        // 新消息覆盖回执后，上一批的收尾不能把它清掉。
        notices.Receive(conversation, mentioned: false);
        Assert.False(notices.Clear(conversation, first));
        Assert.NotNull(notices.Get(conversation));

        notices.Start(conversation, second);
        Assert.False(notices.Clear(conversation, first));
        Assert.True(notices.Clear(conversation, second));
        Assert.Null(notices.Get(conversation));
    }

    [Fact]
    public void Unavailable_replaces_the_receipt_until_a_new_message_arrives()
    {
        var notices = new GroupReplyNotices();
        var conversation = Guid.NewGuid();

        notices.Receive(conversation, mentioned: true);
        Assert.True(notices.Unavailable(conversation, mentioned: true));
        var notice = notices.Get(conversation)!;
        Assert.Equal(GroupReplyPhase.Unavailable, notice.Phase);
        Assert.Null(notice.TurnId);
        Assert.False(notices.Queue(conversation));

        notices.Receive(conversation, mentioned: true);
        Assert.Equal(GroupReplyPhase.Received, notices.Get(conversation)!.Phase);
    }

    [Fact]
    public void Clear_without_batch_filter_releases_the_conversation()
    {
        var notices = new GroupReplyNotices();
        var conversation = Guid.NewGuid();

        Assert.False(notices.Clear(conversation));
        notices.Receive(conversation, mentioned: false);
        Assert.True(notices.Clear(conversation));
        Assert.Null(notices.Get(conversation));
    }
}