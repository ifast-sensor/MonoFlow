namespace MonoFlow.Web;

public enum GroupReplyPhase { Received, Queued, Unavailable, Started }

// 传输层回执：只覆盖"消息已保存"到"回复回合已可见"之间的等待，不进入模型上下文或进度事件。
public sealed record GroupReplyNotice(GroupReplyPhase Phase, DateTime ReceivedAt, bool Mentioned, Guid? TurnId);

// 调用方持有 AgentRunService 的提交互斥门，本类不再加锁。
public sealed class GroupReplyNotices
{
    readonly Dictionary<Guid, GroupReplyNotice> items = [];
    public GroupReplyNotice? Get(Guid conversation) => items.GetValueOrDefault(conversation);
    public bool Receive(Guid conversation, bool mentioned)
    {
        var waiting=Get(conversation);
        if(waiting?.Phase==GroupReplyPhase.Queued)return Set(conversation,waiting with { Mentioned=waiting.Mentioned||mentioned });
        return Set(conversation,new(GroupReplyPhase.Received,DateTime.UtcNow,mentioned,null));
    }
    public bool Queue(Guid conversation) => items.TryGetValue(conversation, out var notice) && notice.Phase is GroupReplyPhase.Received or GroupReplyPhase.Queued
        ? Set(conversation, notice with { Phase = GroupReplyPhase.Queued })
        : false;
    public bool Start(Guid conversation, Guid turn) => items.TryGetValue(conversation, out var notice) ? Set(conversation, notice with { Phase = GroupReplyPhase.Started, TurnId = turn }) : false;
    public bool Unavailable(Guid conversation, bool mentioned) => Set(conversation, new(GroupReplyPhase.Unavailable, DateTime.UtcNow, mentioned, null));
    public bool Clear(Guid conversation, Guid? onlyIfTurn = null)
    {
        if (!items.TryGetValue(conversation, out var notice) || onlyIfTurn.HasValue && notice.TurnId != onlyIfTurn) return false;
        return items.Remove(conversation);
    }
    bool Set(Guid conversation, GroupReplyNotice notice)
    {
        if (items.TryGetValue(conversation, out var old) && old == notice) return false;
        items[conversation] = notice; return true;
    }
}